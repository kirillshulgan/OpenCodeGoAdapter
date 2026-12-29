using System.Text.Json;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.Metrics;
using OpenCodeGoAdapter.Proxy;
using static HostEndToEnd.Scenario;

namespace HostEndToEnd;

internal sealed partial class LifecycleScenario
{
    // Different POST bodies identify replay, while the identical conversation anchor keeps the session.
    private readonly Probe _interrupted = new("restart-interrupted", "restart-anchor");
    private readonly Probe _fresh = new("restart-fresh", "restart-anchor");

    public async Task RunRestartAsync(HttpClient client, AdapterServer server, AdapterProfile remote,
        CancellationToken token)
    {
        var previous = server.RunningServices!;
        var saved = previous.GetRequiredService<HostConnectionService>().Current!;
        var addresses = server.Snapshot.Addresses;
        var metrics = server.Metrics!;
        var history = server.History;
        using (var stream = await OpenAsync(client, remote, _interrupted, token))
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            deadline.CancelAfter(Limit);
            var stop = deadline.Token;
            // Do not cancel or dispose the client to cause shutdown. The local server must do it.
            var disconnected = ExpectAbortAsync(stream, stop);
            Check(!disconnected.IsCompleted && !child.HasExited && metrics.ActiveRequestCount == 1 &&
                remote.Keys[0].Usage() is { Active: 1, Attempts: 1 }, "live remote request before restart");
            var restarting = server.RestartAsync(stop);
            await Task.WhenAll(restarting, disconnected, _interrupted.Closed.Task).WaitAsync(stop);
            var state = await restarting;
            Check(state.State == ServerState.Running && state.Addresses.SequenceEqual(addresses) &&
                !child.HasExited && !ReferenceEquals(server.RunningServices, previous) &&
                ReferenceEquals(server.Metrics, metrics) && history != null && ReferenceEquals(server.History, history),
                "same addresses, history and live Host, fresh local server");
        }

        await WaitForCompletionAsync(metrics, 1, token);
        var cancelled = metrics.GetRecentRequests().Single();
        Check(cancelled is { StatusCode: 200, IsStreaming: true, IsStreamAborted: true,
            Outcome: RequestOutcome.Cancelled } && cancelled.Model == _interrupted.Model &&
            cancelled.SessionId == _interrupted.Session && cancelled.ResponseBytes == Prefix.Length,
            $"restart accounting: {cancelled.Outcome}, aborted={cancelled.IsStreamAborted}");
        var current = server.RunningServices!;
        var restored = current.GetRequiredService<HostConnectionService>().Current;
        var profile = current.GetRequiredService<AdapterProfile[]>().Single(p =>
            p.Settings.Identity == remote.Settings.Identity);
        Check(restored?.Revision == saved.Revision && restored.Address == saved.Address &&
            profile.Settings.RouteMode == RouteMode.AdapterHost && profile.Address == remote.Address &&
            profile.Keys[0].Usage() is { Active: 0, Attempts: 1, Errors: 0, RateLimited: 0 } key &&
            key.AvailableAt == default && profile.Keys[1].Usage().Attempts == 0,
            "restored connection, route and key usage without a new save");
        using var health = await client.GetAsync(new Uri(remote.Address, "/health"), token);
        using var body = JsonDocument.Parse(await health.Content.ReadAsByteArrayAsync(token));
        Check(health.IsSuccessStatusCode && body.RootElement.GetProperty("status").GetString() == "ok" &&
            _calls == 1 && _fresh.Calls == 0, "health on original port without replay");
        Console.WriteLine($"PASS local RestartAsync: {Prefix.Length} B, Cancelled + aborted, provider cancelled; Host PID {child.Id} alive");

        // Send with the original client URL and local credential, not values read from the new server.
        using var fresh = await OpenAsync(client, remote, _fresh, token);
        await FinishStreamAsync(fresh, _fresh, token);
        await WaitForCompletionAsync(metrics, 2, token);
        var rows = metrics.GetRecentRequests();
        Check(rows.Count == 2 && rows[1].RequestId == cancelled.RequestId && rows[0].RequestId != cancelled.RequestId &&
            rows[0] is { IsSuccessful: true, IsStreaming: true, IsStreamAborted: false } &&
            rows[0].Model == _fresh.Model && rows[0].ResponseBytes == Prefix.Length + Tail.Length &&
            rows[0].SessionId == cancelled.SessionId && _fresh.Session == _interrupted.Session, "new SSE in original session");
        Check(metrics.GetStatistics() is { TotalRequests: 2, ActiveRequests: 0, CancelledRequests: 1, FailedRequests: 0,
            SuccessfulRequests: 1, AbortedStreams: 1, TrackedSessions: 1 } && _calls == 2 &&
            _interrupted.Calls == 1 && _fresh.Calls == 1 && !child.HasExited &&
            profile.Keys[0].Usage() is { Attempts: 2, Active: 0, Errors: 0, RateLimited: 0 } &&
            profile.Keys[1].Usage().Attempts == 0, "one cancelled and one successful POST, no retry or key penalty");
        Console.WriteLine($"PASS /health, saved Host connection, same session; fresh SSE {Prefix.Length + Tail.Length} B with DONE and EOF");
    }
}
