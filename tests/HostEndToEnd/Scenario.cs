using System.Net;
using System.Security.Cryptography.X509Certificates;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.Metrics;
using OpenCodeGoAdapter.Proxy;
using OpenCodeGoAdapter.Sessions;
using static HostEndToEnd.TestProvider;

namespace HostEndToEnd;

internal sealed class Scenario(TestProvider provider, int providerPort, X509Certificate2 providerCert,
    int ingressPort, X509Certificate2 ingressCert)
{
    private int _direct;
    private int _remote;

    public static void Check(bool ok, string step)
    {
        if (!ok) throw new InvalidOperationException("Failed: " + step);
    }

    public async Task RunAsync(string directory, string device, FaultScenario? faults,
        LifecycleScenario? lifecycle, CancellationToken token)
    {
        var paths = new ApplicationPaths(directory);
        var url = $"http://127.0.0.1:{TestTls.FreePort()}";
        var pending = new Dictionary<string, string>();
        ProfileSettings Profile(string id, RouteMode route, ClientMode mode, params string[] keys) => new()
        {
            Id = id, Url = $"{url}/{id}/v1", UpstreamBaseUrl = TestTls.Base,
            RequestTimeoutMinutes = faults?.LocalDeadline == true ? 1 : 30,
            RouteMode = route, Compatibility = mode, LocalKeyEnv = ProfileStore.AddSecret(pending, Secret()),
            KeyEnvs = keys.Select(key => ProfileStore.AddSecret(pending, key)).ToArray()
        };
        new ProfileStore(paths).Save([
            Profile("go", RouteMode.AdapterHost, ClientMode.Copilot, provider.Primary, provider.Spare),
            Profile("lab", RouteMode.Direct, ClientMode.Copilot, provider.Direct),
            Profile("native", RouteMode.AdapterHost, ClientMode.OpenCode, provider.Native)
        ], pending);

        WebApplicationBuilder Builder()
        {
            var builder = TestTls.Builder();
            builder.Services.AddRouting();
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddInMemoryCollection();
            builder.Configuration["OpenCodeAdapter:ListenUrl"] = url;
            builder.Configuration["OpenCodeAdapter:UpstreamBaseUrl"] = TestTls.Base;
            return builder;
        }
        await using var server = new AdapterServer(Builder, services =>
        {
            services.AddHttpClient(HostConnectionService.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler((handler, _) => TestTls.Connect((SocketsHttpHandler)handler,
                    TestTls.Ingress, ingressPort, ingressCert, () => Interlocked.Increment(ref _remote)));
            services.AddHttpClient(DirectTransport.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler((handler, _) => TestTls.Connect((SocketsHttpHandler)handler,
                    TestTls.Provider, providerPort, providerCert, () => Interlocked.Increment(ref _direct)));
        }, dataPaths: paths);
        var state = await server.StartAsync(token);
        Check(state.State == ServerState.Running, state.ErrorKey ?? state.State.ToString());
        var settings = server.Settings!;
        await settings.SaveAsync(settings.Current with { Metrics = settings.Current.Metrics with { ToolCalls = true } }, token);
        var services = server.RunningServices!;
        var connection = services.GetRequiredService<HostConnectionService>();
        var result = await connection.SaveAsync(HostConnection.Create("https://" + TestTls.Ingress, device),
            [new(HostOperation.Models, new Uri(TestTls.Base + "models")),
             new(HostOperation.Chat, new Uri(TestTls.Base + "chat/completions"))], token);
        Check(result.Status == HostCheckStatus.Success && _remote == 3 && provider.Calls == 0,
            $"status + permissions: {result.Status}, {_remote} connections");
        var profiles = services.GetRequiredService<AdapterProfile[]>();
        var metrics = server.Metrics!;
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });
        if (lifecycle is { Mode: RunMode.RouteSwitch })
        {
            await lifecycle.RunSwitchAsync(client, server, paths,
                () => (Volatile.Read(ref _direct), Volatile.Read(ref _remote) - 3), token);
            Check((await server.StopAsync(token)).State == ServerState.Stopped, "shutdown after route switch");
            return;
        }
        if (lifecycle is { Mode: RunMode.Restart })
        {
            await lifecycle.RunRestartAsync(client, server, profiles[0], token);
            Check(_direct == 0 && _remote == 3 + 2, "only setup and two explicit remote POSTs");
            Check((await server.StopAsync(token)).State == ServerState.Stopped, "local shutdown after restart");
            return;
        }
        if (lifecycle != null)
        {
            await lifecycle.RunAsync(client, profiles[0], profiles[1], metrics, token);
            Check(_direct == 1 && _remote == 3 + 4, "only one direct control and four remote attempts");
            Check((await server.StopAsync(token)).State == ServerState.Stopped, "local shutdown");
            return;
        }
        if (faults != null)
        {
            await faults.RunAsync(client, profiles[0], metrics, token);
            Check(_direct == 0 && _remote == 3 + faults.ExpectedCalls, "no extra transports");
            Check((await server.StopAsync(token)).State == ServerState.Stopped, "local shutdown");
            return;
        }
        using (var spoof = new HttpRequestMessage(HttpMethod.Get, profiles[0].Settings.Url + "/models"))
        {
            spoof.Headers.Authorization = new("Bearer", profiles[0].LocalKey);
            spoof.Headers.Add(HostProtocol.TargetHeader, "https://unexpected.invalid/v1/models");
            spoof.Headers.Add(HostProtocol.KeyHeader, "ignore");
            using var rejected = await client.SendAsync(spoof, token);
            Check(rejected.StatusCode == HttpStatusCode.BadRequest && _remote == 3 && _direct == 0 &&
                provider.Calls == 0, "reserved IDE headers must fail locally");
        }
        await SendAsync(client, profiles[0], null, Models, token);
        Check(metrics.HistoryCount == 0 && provider.Calls == 1, "models are not chat");
        await SendAsync(client, profiles[0], Chat, Json, token);
        await WaitForCompletionAsync(metrics, 1, token);
        Check(provider.Calls == 3 && metrics.HistoryCount == 1, "one chat after provider retry");
        await SendAsync(client, profiles[0], FollowUp, Events, token);
        await WaitForCompletionAsync(metrics, 2, token);
        Check(_direct == 0 && _remote == 7 && provider.Calls == 4, "remote requests only");
        Console.WriteLine($"PASS models, 429 retry, JSON ({Json.Length} B), SSE ({Events.Length} B, barrier {Split} B)");
        await SendAsync(client, profiles[1], Chat, Json, token);
        await WaitForCompletionAsync(metrics, 3, token);
        Check(_direct == 1 && _remote == 7 && provider.Calls == 5, "direct control");
        await SendAsync(client, profiles[2], Chat, Json, token);
        await WaitForCompletionAsync(metrics, 4, token);
        await SendAsync(client, profiles[2], Other, Json, token);
        await WaitForCompletionAsync(metrics, 5, token);
        Check(_direct == 1 && _remote == 9 && provider.Calls == 7, "mixed routes");
        VerifyMetrics(metrics, profiles);
        Check((await server.StopAsync(token)).State == ServerState.Stopped, "local shutdown");
    }

    // The client can see the final body byte before the server finishes its accounting.
    internal static async Task WaitForCompletionAsync(MetricsCollector metrics, int count, CancellationToken token,
        int active = 0)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        while (metrics.ActiveRequestCount != active || metrics.HistoryCount < count)
            await Task.Delay(10, timeout.Token);
        Check(metrics.HistoryCount == count, $"chat {count} accounted exactly once");
    }

    private async Task SendAsync(HttpClient client, AdapterProfile profile, byte[]? body, byte[] expected,
        CancellationToken token)
    {
        bool stream = expected == Events;
        var path = profile.Settings.Url + (body == null ? "/models" : "/chat/completions");
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, path);
        request.Headers.Authorization = new("Bearer", profile.LocalKey);
        request.Headers.Add("Accept", stream ? "text/event-stream" : "application/json");
        request.Headers.Add("x-interaction-id", Guid.NewGuid().ToString());
        request.Headers.Add("x-opencode-session-id", "test-native-session");
        request.Headers.Add("x-test-private", "local");
        if (body != null)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new("application/json");
        }
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        provider.Failure?.Throw();
        Check(response.StatusCode == HttpStatusCode.OK, $"{profile.Settings.Id} HTTP {(int)response.StatusCode} at provider call {provider.Calls}");
        Check(response.Content.Headers.ContentType?.MediaType == (stream ? "text/event-stream" : "application/json") &&
            !response.Headers.Any(h => HostProtocol.IsReserved(h.Key)) &&
            response.Headers.TryGetValues("x-ratelimit-remaining-requests", out var remaining) &&
            remaining.SequenceEqual(["9"]) && response.Headers.RetryAfter == null, "response headers");
        await using var input = await response.Content.ReadAsStreamAsync(token);
        var actual = new byte[expected.Length];
        if (stream)
        {
            await input.ReadExactlyAsync(actual.AsMemory(0, Split), token);
            Check(actual.AsSpan(0, Split).SequenceEqual(Events.AsSpan(0, Split)), "SSE before UTF-8 continuation");
            provider.Resume.SetResult();
        }
        await input.ReadExactlyAsync(actual.AsMemory(stream ? Split : 0), token);
        Check(actual.SequenceEqual(expected) && await input.ReadAsync(new byte[1], token) == 0, "response bytes and EOF");
    }

    private void VerifyMetrics(MetricsCollector metrics, AdapterProfile[] profiles)
    {
        var history = metrics.GetRecentRequests().Reverse().ToArray();
        Check(history.Length == 5 && history.Select(r => r.RequestId).Distinct().Count() == 5 &&
            history.All(r => r.Outcome == RequestOutcome.Success && r.StatusCode == 200), "five unique successes");
        Check(provider.RemoteSession != provider.DirectSession &&
            history.Select(r => r.SessionId).SequenceEqual(new[] { provider.RemoteSession, provider.RemoteSession,
                provider.DirectSession, provider.NativeSession, provider.NativeSession }), "sessions on the wire");
        for (var i = 0; i < history.Length; i++)
        {
            var row = history[i];
            Check(row.Route == (i == 2 ? RouteMode.Direct : RouteMode.AdapterHost) &&
                row.ToLogData().Route == row.Route, $"captured route {i}");
            var streaming = i == 1;
            Check(row.ResolutionMethod == (i < 3 ? SessionResolutionMethodEnum.ConversationAnchor :
                SessionResolutionMethodEnum.OpenCode), "session method");
            Check(row.IsStreaming == streaming && !row.IsStreamAborted &&
                row.ResponseBytes == (streaming ? Events.Length : Json.Length) &&
                row.ToolCalls == (streaming ? 1 : 0) && row.InputTokens == (streaming ? 13 : 11) &&
                row.OutputTokens == (streaming ? 5 : 7) && (!streaming || row.TTFTSeconds is >= 0), $"metrics row {i}");
        }
        var totals = metrics.GetStatistics();
        Check(totals is { TotalRequests: 5, SuccessfulRequests: 5, ActiveRequests: 0, StreamingRequests: 1,
            TrackedSessions: 3, InputTokens: 57, OutputTokens: 33, ToolCalls: 1 } &&
            totals.ResponseBytes == 4 * Json.Length + Events.Length, "aggregate metrics");
        var usage = profiles.SelectMany(p => p.Keys).Select(k => k.Usage()).ToArray();
        Check(usage.All(k => k.Active == 0) && usage[0].RateLimited == 1 &&
            usage.Select(k => k.Attempts).SequenceEqual([2L, 2L, 1L, 2L]) &&
            usage.Sum(k => k.InputTokens) == 57 && usage.Sum(k => k.OutputTokens) == 33, "key attempts and release");
        Console.WriteLine($"PASS Copilot + OpenCode, 3 sessions, 1 tool call, tokens 57/33, {totals.ResponseBytes} B");
    }
}
