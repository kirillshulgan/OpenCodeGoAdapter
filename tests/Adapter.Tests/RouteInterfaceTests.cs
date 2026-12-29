using System.Net;
using Microsoft.Extensions.Options;
using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.UI.Screens;

namespace Adapter.Tests;

public sealed partial class ServerLifecycleTests
{
    private sealed class RouteTerminal : ConnectionTerminal
    {
        public List<string> Pages { get; } = [];
        private readonly Queue<ConsoleKey> _keys = new([ConsoleKey.M, ConsoleKey.S,
            ConsoleKey.RightArrow, ConsoleKey.M, ConsoleKey.Escape]);
        public override void Show(string page) => Pages.Add(page);
        public override ValueTask<ConsoleKeyInfo> ReadAsync(CancellationToken token) =>
            ValueTask.FromResult(new ConsoleKeyInfo('\0', _keys.Dequeue(), false, false, false));
    }

    [Theory]
    [InlineData("ru")]
    [InlineData("en")]
    public async Task ProfileConsoleChecksModelsAndUsageOnEachRouteEvenWhenHostDeniesAccess(string locale)
    {
        if (!OperatingSystem.IsWindows()) return;
        var port = FreePort();
        var pending = new Dictionary<string, string>();
        ProfileSettings Profile(string id, RouteMode mode) => new()
        {
            Id = id, Url = Url(port) + "/" + id + "/v1", RouteMode = mode,
            UpstreamBaseUrl = $"https://opencode.ai/{id}/v1/", Quota = QuotaSource.Go,
            LocalKeyEnv = ProfileStore.AddSecret(pending, id + "-local-test"),
            KeyEnvs = [ProfileStore.AddSecret(pending, id + "-provider-test")]
        };
        new ProfileStore(Paths).Save([Profile("remote", RouteMode.AdapterHost), Profile("local", RouteMode.Direct)], pending);
        var host = new RemoteHandler
        {
            Work = (r, call, _) =>
            {
                Assert.Equal(OriginalHost + (call == 1 ? "/host/v1/usage" : "/host/v1/models"), r.RequestUri!.AbsoluteUri);
                Assert.Equal(call == 1 ? UpstreamTarget.GoUsageUrl : "https://opencode.ai/remote/v1/models",
                    Assert.Single(r.Headers.GetValues(HostProtocol.TargetHeader)));
                Assert.True(r.Headers.GetValues(HostProtocol.KeyHeader).SequenceEqual(["remote-provider-test"]));
                var reply = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("private-body") };
                reply.Headers.Add(HostProtocol.SourceHeader, "host");
                return Task.FromResult(reply);
            }
        };
        var direct = new RemoteHandler
        {
            Work = (r, call, _) =>
            {
                Assert.Equal(call == 1 ? UpstreamTarget.GoUsageUrl : "https://opencode.ai/local/v1/models",
                    r.RequestUri!.AbsoluteUri);
                Assert.True(r.Headers.Authorization?.Parameter == "local-provider-test");
                Assert.DoesNotContain(r.Headers, h => HostProtocol.IsReserved(h.Key));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(call == 1 ? UsageJson : """{"data":[{"id":"demo"}]}""")
                });
            }
        };
        await using var server = new AdapterServer(() => Builder(port), services =>
        {
            services.AddHttpClient(DirectTransport.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => direct);
            services.AddHttpClient(HostConnectionService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => host);
        });
        Assert.Equal(ServerState.Running, (await server.StartAsync()).State);
        await SaveHostAsync(server, OriginalHost, 'a');
        var settings = server.Settings!;
        await settings.SaveSharedAsync(settings.Shared with
        {
            Language = locale, Diagnostics = settings.Shared.Diagnostics with { ShowModelRequests = true }
        });
        T Get<T>() where T : notnull => server.RunningServices!.GetRequiredService<T>();
        var profiles = Get<AdapterProfile[]>();
        var terminal = new RouteTerminal();
        var screen = new ProfileScreen(Get<ProfileManager>(), profiles, terminal, server.Language,
            Get<CredentialService>(), Get<IOptions<OpenCodeAdapterOptions>>(), Get<IProviderChecks>(), settings,
            Get<RouteOverview>());
        await screen.ShowAsync(false, default);
        Assert.Equal(2, host.Calls);
        Assert.Equal(2, direct.Calls);
        Assert.Equal(KeyMode.Pinned, profiles[0].Settings.Selection);
        Assert.True(profiles[0].Keys[0].Usage().Stale);
        Assert.Equal(0, profiles[0].Keys[0].Usage().Errors);
        Assert.Equal(76, profiles[1].Keys[0].Usage().Quota!.Windows[0].Remaining);
        Assert.All(profiles, p => Assert.Equal(1, p.Keys[0].Usage().Attempts));
        Assert.Equal(0, server.Metrics!.GetStatistics().TotalRequests);
        Assert.Empty(server.Metrics.GetRecentRequests());
        Assert.Contains(terminal.Pages, p => p.Contains(server.Language.Format("Connection.ModelsHostError", 502)));
        Assert.Contains(server.Language.Format("Connection.ModelsCount", 1), terminal.Pages.Last());
        var entries = server.History!.GetSnapshot().Where(e => e.Request?.IsModelRequest == true).ToArray();
        Assert.Equal(2, entries.Length);
        foreach (var (mode, code) in new[] { (RouteMode.Direct, 200), (RouteMode.AdapterHost, 502) })
        {
            var entry = Assert.Single(entries, e => e.Request!.Route == mode);
            Assert.Equal(code, entry.Request!.StatusCode);
            Assert.Contains(server.Language["Route." + mode], Get<RequestLogFormatter>().FormatLine(entry, settings.Current));
        }
        var output = JsonSerializer.Serialize(new { terminal.Pages, entries });
        Assert.DoesNotContain("provider-test", output);
        Assert.DoesNotContain("local-test", output);
        Assert.DoesNotContain("private-body", output);
        Assert.DoesNotContain(new string('a', 64), output);
    }
}
