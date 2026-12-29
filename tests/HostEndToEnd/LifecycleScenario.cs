using System.Diagnostics;
using System.Net;
using System.Text.Json;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Metrics;
using OpenCodeGoAdapter.Proxy;
using static HostEndToEnd.Scenario;

namespace HostEndToEnd;

internal sealed partial class LifecycleScenario(Process child, TestProvider keys, RunMode mode)
{
    public RunMode Mode => mode;

    private sealed class Probe(string model, string? anchor = null, bool control = false)
    {
        public string Model => model;
        public bool Control => control;
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public byte[] Ending { get; } = model.StartsWith("switch-", StringComparison.Ordinal)
            ? [.. System.Text.Encoding.UTF8.GetBytes($"data: {{\"model\":\"{model}\",\"choices\":[]}}\n\n"), .. Tail]
            : Tail;
        public byte[] Body { get; } = JsonSerializer.SerializeToUtf8Bytes(new
        {
            model, stream = true, messages = new[] { new { role = "user", content = anchor ?? model } }
        });
        public TaskCompletionSource Accepted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? Session { get; set; }
        public int Calls;
    }

    private readonly Probe _pending = new("cancel-before-headers");
    private readonly Probe _cancel = new("cancel-sse");
    private readonly Probe _shutdown = new("stop-host");
    private readonly Probe _direct = new("direct-control", control: true);
    private readonly Probe _offline = new("host-offline");
    private static readonly byte[] Prefix = "data: {\"choices\":[{\"delta\":{\"content\":\"тест\"}}]}\n\n"u8.ToArray();
    private static readonly byte[] Tail = "data: {\"choices\":[{\"delta\":{\"content\":\"конец\"}}]}\n\ndata: [DONE]\n\n"u8.ToArray();
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(6);
    private int _calls;

    public async Task HandleAsync(HttpContext context)
    {
        Interlocked.Increment(ref _calls);
        var request = context.Request;
        var aborted = context.RequestAborted;
        using var input = new MemoryStream();
        await request.Body.CopyToAsync(input, aborted);
        var bytes = input.ToArray();
        Probe[] expected = Mode switch
        {
            RunMode.Restart => [_interrupted, _fresh],
            RunMode.RouteSwitch => _switches,
            _ => [_pending, _cancel, _shutdown, _direct]
        };
        var probe = expected.Single(p => bytes.SequenceEqual(p.Body));
        try
        {
            Check(Interlocked.Increment(ref probe.Calls) == 1 && request.IsHttps && request.Method == "POST" &&
                request.Path == "/test/v1/chat/completions" && !request.Headers.Keys.Any(HostProtocol.IsReserved) &&
                request.Headers.Authorization == "Bearer " + (probe.Control ? keys.Direct : keys.Primary),
                "one POST via the expected profile");
            probe.Session = request.Headers["x-opencode-session"].ToString();
            Check(Guid.TryParseExact(probe.Session, "D", out _), "provider session");
            if (probe != _pending)
            {
                context.Response.ContentType = "text/event-stream";
                await context.Response.Body.WriteAsync(Prefix, aborted);
                await context.Response.Body.FlushAsync(aborted);
            }
            probe.Accepted.SetResult();
            if (probe == _direct || probe == _fresh || Mode == RunMode.RouteSwitch)
            {
                await probe.Resume.Task.WaitAsync(TimeSpan.FromSeconds(25), aborted);
                await context.Response.Body.WriteAsync(probe.Ending, aborted);
            }
            else
            {
                // Never manufacture a provider disconnect. Only the network peer can signal success.
                var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = aborted.Register(() => disconnected.TrySetResult());
                await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(15));
            }
            probe.Closed.SetResult();
        }
        catch (Exception ex)
        {
            probe.Accepted.TrySetException(ex);
            probe.Closed.TrySetException(ex);
            throw;
        }
    }

    public async Task RunAsync(HttpClient client, AdapterProfile remote, AdapterProfile direct,
        MetricsCollector metrics, CancellationToken token)
    {
        using (var ide = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            var pending = SendAsync(client, remote, _pending, ide.Token);
            await _pending.Accepted.Task.WaitAsync(Limit, token);
            Check(!pending.IsCompleted, "IDE still waiting for headers");
            ide.Cancel();
            try
            {
                using var unexpected = await pending.WaitAsync(Limit, token);
                throw new InvalidOperationException("Unexpected response after cancellation.");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        }
        await VerifyCancelAsync(_pending, 1, remote, metrics, token);

        using (var response = await OpenAsync(client, remote, _cancel, token))
        using (var ide = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            // ResponseHeadersRead has finished: cancel the outstanding body read, not the completed send.
            var body = await response.Content.ReadAsStreamAsync(token);
            var next = body.ReadAsync(new byte[1], ide.Token).AsTask();
            Check(!next.IsCompleted, "active IDE read");
            ide.Cancel();
            try
            {
                await next.WaitAsync(Limit, token);
                throw new InvalidOperationException("SSE read completed instead of cancelling.");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        }
        await VerifyCancelAsync(_cancel, 2, remote, metrics, token);

        using var control = await OpenAsync(client, direct, _direct, token);
        using var stream = await OpenAsync(client, remote, _shutdown, token);
        Check(metrics.ActiveRequestCount == 2 && direct.Keys[0].Usage().Active == 1 &&
            remote.Keys[0].Usage().Active == 1 && !_shutdown.Closed.Task.IsCompleted, "both routes live");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        stop.CancelAfter(Limit);
        await child.StandardInput.WriteLineAsync("stop-host");
        await ExpectAbortAsync(stream, stop.Token);
        await _shutdown.Closed.Task.WaitAsync(stop.Token);
        Check(await child.StandardOutput.ReadLineAsync(stop.Token) == "host stopped", "Host shutdown acknowledgement");
        await WaitForCompletionAsync(metrics, 3, stop.Token, active: 1);
        var aborted = metrics.GetRecentRequests().Single(r => r.Model == _shutdown.Model);
        Check(aborted is { StatusCode: 200, IsStreaming: true, IsStreamAborted: true,
            Outcome: RequestOutcome.StreamAborted } && aborted.ResponseBytes == Prefix.Length,
            "one aborted stream with no appended bytes");
        await HostProcess.StopAsync(child, 3, stop.Token);
        Console.WriteLine($"PASS Host StopAsync during SSE: {Prefix.Length} B, StreamAborted, provider cancelled, child exited");

        using var offline = await SendAsync(client, remote, _offline, token);
        Check(offline.StatusCode == HttpStatusCode.BadGateway, "offline Host fails closed");
        await WaitForCompletionAsync(metrics, 4, token, active: 1);
        Check(!_direct.Closed.Task.IsCompleted && direct.Keys[0].Usage().Active == 1, "direct SSE survived Host exit");
        await FinishStreamAsync(control, _direct, token);
        await WaitForCompletionAsync(metrics, 5, token);
        var rows = metrics.GetRecentRequests();
        Check(rows.Select(r => r.RequestId).Distinct().Count() == 5 &&
            rows.Single(r => r.Model == _offline.Model) is { StatusCode: 502, Outcome: RequestOutcome.ConnectionError } &&
            rows.Single(r => r.Model == _direct.Model) is { IsSuccessful: true, IsStreaming: true } ok &&
            ok.ResponseBytes == Prefix.Length + Tail.Length, "independent final outcomes");
        Check(metrics.GetStatistics() is { TotalRequests: 5, SuccessfulRequests: 1, CancelledRequests: 2,
            FailedRequests: 2, TimedOutRequests: 0, ActiveRequests: 0, AbortedStreams: 1 }, "lifecycle metrics");
        Check(_calls == 4 && remote.Keys[0].Usage() is { Attempts: 4, Active: 0, RateLimited: 0, Errors: 0 } &&
            remote.Keys[1].Usage() is { Attempts: 0, Active: 0 } &&
            direct.Keys[0].Usage() is { Attempts: 1, Active: 0 }, "no replay or spare key");
        Console.WriteLine("PASS offline Host: 502; concurrent Direct SSE: exact tail, DONE and EOF; 5 outcomes");
    }

    private static async Task ExpectAbortAsync(HttpResponseMessage response, CancellationToken token)
    {
        var body = await response.Content.ReadAsStreamAsync(token);
        try
        {
            var extra = await body.ReadAsync(new byte[1], token);
            throw new InvalidOperationException(extra == 0 ? "Unexpected clean EOF" : "Unexpected SSE tail");
        }
        catch (IOException) when (!token.IsCancellationRequested) { }
    }

    private static async Task FinishStreamAsync(HttpResponseMessage response, Probe probe, CancellationToken token)
    {
        probe.Resume.SetResult();
        var body = await response.Content.ReadAsStreamAsync(token);
        var actual = new byte[probe.Ending.Length];
        await body.ReadExactlyAsync(actual, token);
        Check(actual.SequenceEqual(probe.Ending) && await body.ReadAsync(new byte[1], token) == 0, "SSE tail and EOF");
        await probe.Closed.Task.WaitAsync(Limit, token);
    }

    private static async Task VerifyCancelAsync(Probe probe, int count, AdapterProfile profile,
        MetricsCollector metrics, CancellationToken token)
    {
        await probe.Closed.Task.WaitAsync(Limit, token);
        await WaitForCompletionAsync(metrics, count, token);
        var row = metrics.GetRecentRequests().Single(r => r.Model == probe.Model);
        var key = profile.Keys[0].Usage();
        Check(row.IsCancelled && !row.IsStreamAborted && row.IsStreaming == (count == 2) &&
            row.ResponseBytes == (count == 1 ? 0 : Prefix.Length) && key.Active == 0 && key.Attempts == count &&
            profile.Keys[1].Usage().Attempts == 0, "IDE cancellation accounting");
        Check(key.Errors == 0 && key.RateLimited == 0 && key.AvailableAt == default,
            $"{probe.Model}: expected no key penalty, got {key.Errors} errors");
        Console.WriteLine($"PASS {probe.Model}: Cancelled, {row.ResponseBytes} B, provider cancelled, slot released");
    }

    private static async Task<HttpResponseMessage> OpenAsync(HttpClient client, AdapterProfile profile,
        Probe probe, CancellationToken token)
    {
        var response = await SendAsync(client, profile, probe, token);
        try
        {
            Check(response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentType?.MediaType ==
                "text/event-stream" && !response.Headers.Any(h => HostProtocol.IsReserved(h.Key)), "SSE headers");
            var body = await response.Content.ReadAsStreamAsync(token);
            var actual = new byte[Prefix.Length];
            await body.ReadExactlyAsync(actual, token);
            await probe.Accepted.Task.WaitAsync(Limit, token);
            Check(actual.SequenceEqual(Prefix) && !probe.Closed.Task.IsCompleted, "live SSE prefix");
            return response;
        }
        catch { response.Dispose(); throw; }
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, AdapterProfile profile,
        Probe probe, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, profile.Settings.Url + "/chat/completions")
        {
            Content = new ByteArrayContent(probe.Body)
        };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Authorization = new("Bearer", profile.LocalKey);
        request.Headers.Add("Accept", "text/event-stream");
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
    }
}
