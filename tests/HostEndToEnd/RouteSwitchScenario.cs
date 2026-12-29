using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.Proxy;
using static HostEndToEnd.Scenario;

namespace HostEndToEnd;

internal sealed partial class LifecycleScenario
{
    // Every POST has a unique body and tail, but the conversation anchor survives the route change.
    private readonly Probe[] _switches =
    [
        new("switch-old-host", "switch-anchor"), new("switch-control-1", "control-anchor", true),
        new("switch-new-direct", "switch-anchor"), new("switch-old-direct", "switch-anchor"),
        new("switch-control-2", "control-anchor", true), new("switch-new-host", "switch-anchor")
    ];

    public async Task RunSwitchAsync(HttpClient client, AdapterServer server, ApplicationPaths paths,
        Func<(int Direct, int Host)> connections, CancellationToken token)
    {
        var services = server.RunningServices!;
        var live = services.GetRequiredService<AdapterProfile[]>();
        var manager = services.GetRequiredService<ProfileManager>();
        var overview = services.GetRequiredService<RouteOverview>();
        var connection = services.GetRequiredService<HostConnectionService>();
        var saved = connection.Current!;
        var metrics = server.Metrics!;
        var original = live[0];
        var control = live[1];
        var addresses = server.Snapshot.Addresses;
        var expected = (Direct: 0, Host: 0);

        void VerifyTraffic(RouteMode mode)
        {
            if (mode == RouteMode.Direct) expected.Direct++;
            else expected.Host++;
            Check(connections() == expected && _calls == expected.Direct + expected.Host,
                $"unexpected physical path at POST {_calls}");
        }

        for (var offset = 0; offset < _switches.Length; offset += 3)
        {
            var before = live[0].Settings.RouteMode;
            var after = before == RouteMode.AdapterHost ? RouteMode.Direct : RouteMode.AdapterHost;
            var first = _switches[offset];
            var other = _switches[offset + 1];
            var next = _switches[offset + 2];
            // Keep using the original local URL and credential, even after the array entry changes.
            using var old = await OpenAsync(client, original, first, token);
            VerifyTraffic(before);
            using var sibling = await OpenAsync(client, control, other, token);
            VerifyTraffic(RouteMode.Direct);
            void BothStreaming()
            {
                Check(metrics.ActiveRequestCount == 2 && original.Keys[0].Usage().Active == 1 &&
                    control.Keys[0].Usage().Active == 1 && !first.Closed.Task.IsCompleted &&
                    !other.Closed.Task.IsCompleted && !child.HasExited, "two independent open streams");
            }
            BothStreaming();
            Check(manager.SetRouteMode(original.Settings.Identity, after).Succeeded, "save one live route");
            var persisted = AdapterProfiles.Load(paths);
            var routes = overview.Capture().Endpoints;
            Check(server.RunningServices == services && server.Snapshot.State == ServerState.Running &&
                server.Snapshot.Addresses.SequenceEqual(addresses) && connection.Current == saved &&
                live[0].Keys == original.Keys && live[0].LocalKey == original.LocalKey && live[1] == control &&
                live[0].Settings.RouteMode == after && persisted[0].Settings.RouteMode == after &&
                persisted[1].Settings.RouteMode == RouteMode.Direct && routes[0].Mode == after &&
                routes[1].Mode == RouteMode.Direct && connections() == expected, "hot update without reconnecting");
            BothStreaming();

            using var fresh = await OpenAsync(client, original, next, token);
            VerifyTraffic(after);
            Check(metrics.ActiveRequestCount == 3 && original.Keys[0].Usage().Active == 2 &&
                first.Session == next.Session && first.Session != other.Session, "new route, same session and pool");
            await FinishStreamAsync(fresh, next, token);
            await WaitForCompletionAsync(metrics, offset + 1, token, active: 2);
            BothStreaming();
            await FinishStreamAsync(old, first, token);
            await WaitForCompletionAsync(metrics, offset + 2, token, active: 1);
            Check(!other.Closed.Task.IsCompleted && control.Keys[0].Usage().Active == 1, "sibling still live");
            await FinishStreamAsync(sibling, other, token);
            await WaitForCompletionAsync(metrics, offset + 3, token);
            foreach (var (probe, route) in new[] { (first, before), (other, RouteMode.Direct), (next, after) })
            {
                var row = metrics.GetRecentRequests().Single(r => r.Model == probe.Model);
                Check(probe.Calls == 1 && row is { IsStreaming: true, IsSuccessful: true, StatusCode: 200,
                    IsStreamAborted: false } && row.Route == route && row.ToLogData().Route == route &&
                    row.ResponseBytes == Prefix.Length + probe.Ending.Length && row.SessionId == probe.Session,
                    "one successful record on the original path for " + probe.Model);
            }
            Console.WriteLine($"PASS {before} -> {after}: two active SSE, new POST completed first, exact tails + DONE + EOF");
        }
        Check(_calls == 6 && connections() == (4, 2) && !child.HasExited &&
            metrics.GetRecentRequests().Select(r => r.RequestId).Distinct().Count() == 6 &&
            metrics.GetStatistics() is { SuccessfulRequests: 6, TotalRequests: 6, ActiveRequests: 0,
                TrackedSessions: 2, AbortedStreams: 0, StreamingRequests: 6, PeakActiveRequests: 3 } &&
            original.Keys[0].Usage() is { Active: 0, Attempts: 4, Errors: 0, RateLimited: 0 } &&
            original.Keys[1].Usage().Attempts == 0 &&
            control.Keys[0].Usage() is { Active: 0, Attempts: 2, Errors: 0, RateLimited: 0 },
            "six unique SSE completions, two sessions, unchanged pools");
        Console.WriteLine("PASS 4 direct + 2 relayed POSTs, no restart, replay, spare key or missing history");
    }
}
