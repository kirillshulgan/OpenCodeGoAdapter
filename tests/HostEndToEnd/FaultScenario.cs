using System.Net;
using System.Text.Json;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Metrics;
using OpenCodeGoAdapter.Proxy;
using static HostEndToEnd.Scenario;

namespace HostEndToEnd;

internal sealed class FaultScenario(RunMode mode, string primary, Func<Task> cutIngress)
{
    private enum Phase { BeforeHeaders, HeadersOnly, Streaming, Recovery }
    private enum Fault { ProviderDisconnect, Deadline, IngressDisconnect, None }

    private sealed class Probe(Phase phase, Fault fault)
    {
        public Phase Stage => phase;
        public bool Timeout => fault == Fault.Deadline;
        public bool CutIngress => fault == Fault.IngressDisconnect;
        public string Name => $"{phase}/{fault}";
        public string Model { get; } = $"probe-{phase}-{fault}";
        public byte[] Body { get; } = JsonSerializer.SerializeToUtf8Bytes(new
        {
            model = $"probe-{phase}-{fault}", stream = phase != Phase.Recovery,
            messages = new[] { new { role = "user", content = $"{phase}:{fault}" } }
        });
        public TaskCompletionSource Consumed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
    }

    private static readonly byte[] Prefix = "data: {\"choices\":[{\"delta\":{\"content\":\"тест\"}}]}\n\n"u8.ToArray();
    private readonly Probe[] _cases = mode == RunMode.LocalTimeout
        ? [new(Phase.BeforeHeaders, Fault.Deadline), new(Phase.Streaming, Fault.Deadline)]
        : [new(Phase.BeforeHeaders, Fault.ProviderDisconnect), new(Phase.BeforeHeaders, Fault.Deadline),
           new(Phase.HeadersOnly, Fault.ProviderDisconnect), new(Phase.HeadersOnly, Fault.Deadline),
           new(Phase.Streaming, Fault.ProviderDisconnect), new(Phase.Streaming, Fault.Deadline),
           new(Phase.BeforeHeaders, Fault.IngressDisconnect), new(Phase.Streaming, Fault.IngressDisconnect)];
    private readonly Probe _recovery = new(Phase.Recovery, Fault.None);
    public bool LocalDeadline => mode == RunMode.LocalTimeout;
    public int ExpectedCalls => _cases.Length + 1;
    private int _calls;

    // Match the exact test POST rather than assuming a particular arrival order.
    public async Task HandleAsync(HttpContext context)
    {
        Interlocked.Increment(ref _calls);
        var request = context.Request;
        var aborted = context.RequestAborted;
        using var body = new MemoryStream();
        await request.Body.CopyToAsync(body, aborted);
        var bytes = body.ToArray();
        var probe = _cases.Append(_recovery).Single(p => bytes.SequenceEqual(p.Body));
        try
        {
            Check(Interlocked.Increment(ref probe.Calls) == 1 && request.IsHttps &&
                request.Method == "POST" && request.Path == "/test/v1/chat/completions" &&
                request.Headers.Authorization == "Bearer " + primary &&
                !request.Headers.Keys.Any(HostProtocol.IsReserved), "single provider POST with primary key");
            var response = context.Response;
            if (probe.Stage == Phase.Recovery)
            {
                response.ContentType = "application/json";
                await response.Body.WriteAsync(TestProvider.Json, aborted);
            }
            else
            {
                if (probe.Stage != Phase.BeforeHeaders)
                {
                    response.ContentType = "text/event-stream";
                    response.Headers["x-ratelimit-remaining-requests"] = "42";
                    await response.StartAsync(aborted);
                    if (probe.Stage == Phase.Streaming)
                        await response.Body.WriteAsync(Prefix, aborted);
                    await response.Body.FlushAsync(aborted);
                }
                // Do not cut the connection until the IDE has actually read the prefix.
                if (probe.Stage == Phase.Streaming)
                    await probe.Consumed.Task.WaitAsync(TimeSpan.FromSeconds(8), aborted);
                if (probe.CutIngress) await cutIngress();
                if (probe.Timeout || probe.CutIngress)
                {
                    // Only the real remote disconnect can pass this assertion, not a fixture timeout.
                    try { await Task.Delay(TimeSpan.FromSeconds(LocalDeadline ? 75 : 10), aborted); }
                    catch (OperationCanceledException) when (aborted.IsCancellationRequested) { }
                    Check(aborted.IsCancellationRequested, "provider did not see cancellation");
                }
                else context.Abort();
            }
            probe.Finished.TrySetResult();
        }
        catch (Exception error)
        {
            probe.Finished.TrySetException(error);
            throw;
        }
    }

    public async Task RunAsync(HttpClient client, AdapterProfile profile, MetricsCollector metrics, CancellationToken token)
    {
        if (LocalDeadline)
        {
            // Exercise the real one-minute minimum for both requests concurrently.
            await Task.WhenAll(_cases.Select(p => ExerciseAsync(client, profile, p, token)));
        }
        else
        {
            foreach (var probe in _cases)
                await ExerciseAsync(client, profile, probe, token);
        }
        await WaitForCompletionAsync(metrics, _cases.Length, token);
        var rows = metrics.GetRecentRequests();
        Check(rows.Select(r => r.RequestId).Distinct().Count() == _cases.Length &&
            rows.All(r => !r.IsSuccessful && !r.IsCancelled), "one failed result per POST");
        foreach (var probe in _cases)
        {
            var row = rows.Single(r => r.Model == probe.Model);
            var started = probe.Stage == Phase.Streaming;
            var outcome = started && !LocalDeadline ? RequestOutcome.StreamAborted :
                probe.Timeout ? RequestOutcome.Timeout :
                probe.CutIngress ? RequestOutcome.ConnectionError : RequestOutcome.HttpError;
            Check(row.Outcome == outcome && row.IsStreamAborted == started &&
                row.StatusCode == (started ? 200 : probe.Timeout ? 504 : 502) &&
                row.ResponseBytes == (started ? Prefix.Length : 0), $"metrics {probe.Name}: {row.Outcome}");
            if (probe.Timeout)
                Check(row.DurationSeconds >= (LocalDeadline ? 59 : 2.5), $"premature timeout: {probe.Name}");
            Console.WriteLine($"PASS {probe.Name}: HTTP {row.StatusCode}, {row.Outcome}, {row.ResponseBytes} B");
        }
        await ExerciseAsync(client, profile, _recovery, token);
        await WaitForCompletionAsync(metrics, ExpectedCalls, token);
        var totals = metrics.GetStatistics();
        Check(totals.TotalRequests == ExpectedCalls && totals.FailedRequests == _cases.Length &&
            totals.SuccessfulRequests == 1 && totals.AbortedStreams == (LocalDeadline ? 1 : 3) &&
            totals.TimedOutRequests == 2 && metrics.GetRecentRequests()[0].IsSuccessful, "recovery and totals");
        var key = profile.Keys[0].Usage();
        Check(_calls == ExpectedCalls && key.Attempts == ExpectedCalls && key.Active == 0 &&
            key.Errors == 0 && key.RateLimited == 0 && profile.Keys[1].Usage() is { Attempts: 0, Active: 0 },
            "no key penalty, switch or replay");
        Console.WriteLine($"PASS recovery: {ExpectedCalls} POSTs, no occupied slots, spare key unused");
    }

    private static async Task ExerciseAsync(HttpClient client, AdapterProfile profile, Probe probe, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, profile.Settings.Url + "/chat/completions")
        {
            Content = new ByteArrayContent(probe.Body)
        };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Authorization = new("Bearer", profile.LocalKey);
        request.Headers.Add("Accept", probe.Stage == Phase.Recovery ? "application/json" : "text/event-stream");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        Check(!response.Headers.Any(h => HostProtocol.IsReserved(h.Key)), "private response headers");
        if (probe.Stage == Phase.Streaming)
        {
            Check(response.StatusCode == HttpStatusCode.OK &&
                response.Content.Headers.ContentType?.MediaType == "text/event-stream", "initial SSE headers");
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            var actual = new byte[Prefix.Length];
            await stream.ReadExactlyAsync(actual, token);
            Check(actual.SequenceEqual(Prefix), "exact initial SSE bytes");
            probe.Consumed.SetResult();
            try
            {
                var extra = await stream.ReadAsync(new byte[1], token);
                throw new InvalidOperationException(extra == 0 ? "Unexpected clean EOF" : "Extra bytes after abort");
            }
            catch (IOException) when (!token.IsCancellationRequested) { }
        }
        else if (probe.Stage == Phase.Recovery)
        {
            Check(response.StatusCode == HttpStatusCode.OK &&
                (await response.Content.ReadAsByteArrayAsync(token)).SequenceEqual(TestProvider.Json), "recovery response");
        }
        else
        {
            Check((int)response.StatusCode == (probe.Timeout ? 504 : 502) &&
                response.Content.Headers.ContentType?.MediaType == "application/json" &&
                !response.Headers.Contains("x-ratelimit-remaining-requests"), "safe error before body");
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
            Check(json.RootElement.GetProperty("error").GetProperty("type").GetString() ==
                (probe.Timeout ? "timeout_error" : probe.CutIngress ? "upstream_error" : "host_error"), "error type");
        }
        await probe.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        Check(probe.Calls == 1, "single attempt");
    }
}
