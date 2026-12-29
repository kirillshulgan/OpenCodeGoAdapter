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
        var probe = _switches.Single(p => bytes.SequenceEqual(p.Body));
        try
        {
            Check(Interlocked.Increment(ref probe.Calls) == 1 && request.IsHttps && request.Method == "POST" &&
                request.Path == "/test/v1/chat/completions" && !request.Headers.Keys.Any(HostProtocol.IsReserved) &&
                request.Headers.Authorization == "Bearer " + (probe.Control ? keys.Direct : keys.Primary),
                "one POST via the expected profile");
            probe.Session = request.Headers["x-opencode-session"].ToString();
            Check(Guid.TryParseExact(probe.Session, "D", out _), "provider session");
            context.Response.ContentType = "text/event-stream";
            await context.Response.Body.WriteAsync(Prefix, aborted);
            await context.Response.Body.FlushAsync(aborted);
            probe.Accepted.SetResult();
            await probe.Resume.Task.WaitAsync(TimeSpan.FromSeconds(25), aborted);
            await context.Response.Body.WriteAsync(probe.Ending, aborted);
            probe.Closed.SetResult();
        }
        catch (Exception ex)
        {
            probe.Accepted.TrySetException(ex);
            probe.Closed.TrySetException(ex);
            throw;
        }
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
