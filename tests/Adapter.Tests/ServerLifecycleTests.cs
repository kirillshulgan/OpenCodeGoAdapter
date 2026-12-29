using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Hosting;
using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Hosting;

namespace Adapter.Tests;

public sealed partial class ServerLifecycleTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("AdapterLifecycle-");
    private readonly HttpClient _client = new(new HttpClientHandler { UseProxy = false })
        { Timeout = TimeSpan.FromSeconds(10) };
    private ApplicationPaths Paths => new(_root.FullName);
    private static string Url(int port) => $"http://127.0.0.1:{port}";

    private WebApplicationBuilder Builder(int port) => WebApplication.CreateBuilder(new WebApplicationOptions
    {
        ContentRootPath = _root.FullName,
        Args = ["--data-directory", _root.FullName, "--OpenCodeAdapter:ListenUrl", Url(port)]
    });

    private static TcpListener Listen(int port = 0)
    {
        var listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
        listener.Start();
        return listener;
    }

    private static int Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;
    private static int FreePort()
    {
        using var listener = Listen();
        return Port(listener);
    }

    private void SaveProfiles(params int[] ports)
    {
        var pending = new Dictionary<string, string>();
        var profiles = ports.Select((p, i) => new ProfileSettings
        {
            Id = $"p{i}", Url = Url(p) + "/go/v1", UpstreamBaseUrl = "https://example.invalid/v1/",
            LocalKeyEnv = ProfileStore.AddSecret(pending, "local-test"),
            KeyEnvs = [ProfileStore.AddSecret(pending, "one"), ProfileStore.AddSecret(pending, "two")]
        }).ToArray();
        new ProfileStore(Paths).Save(profiles, pending);
    }

    [Fact]
    public async Task RepeatedCommandsReusePortAndHistoryWithoutConsole()
    {
        var port = FreePort();
        var count = 0;
        await using var server = new AdapterServer(() =>
        {
            count++;
            return Builder(port);
        }, services => services.AddSingleton(new CredentialService(new CredentialStore(Paths), "local", "remote")));
        Assert.Equal(ServerState.Stopped, server.Snapshot.State);
        var starts = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => server.StartAsync()));
        Assert.All(starts, s => Assert.Equal(ServerState.Running, s.State));
        Assert.Equal(1, count);
        Assert.DoesNotContain(server.RunningServices!.GetServices<IHostedService>(),
            s => s.GetType().Assembly == typeof(ConsoleLogWriter).Assembly);
        Assert.DoesNotContain(typeof(AdapterServer).Assembly.GetReferencedAssemblies(),
            a => a.Name is "OpenCodeGoAdapter" or "Spectre.Console" or "PresentationFramework");
        var history = server.History;
        var metrics = server.Metrics;
        using var health = await _client.GetAsync(Url(port) + "/health");
        Assert.True(health.IsSuccessStatusCode);
        using var rejected = await _client.GetAsync(Url(port) + "/v1/models");
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        await Task.WhenAll(server.StopAsync(), server.StopAsync());
        Assert.Null(server.RunningServices);
        Assert.Equal(ServerState.Running, (await server.StartAsync()).State);
        Assert.Same(history, server.History);
        Assert.Same(metrics, server.Metrics);
        using var again = await _client.GetAsync(Url(port) + "/health");
        Assert.True(again.IsSuccessStatusCode);
    }

    [Fact]
    public async Task SetupCanCancelOrSaveBeforeOptionsValidation()
    {
        var port = FreePort();
        var save = false;
        await using var server = new AdapterServer(() => Builder(port),
            services => services.AddSingleton(new CredentialService(new CredentialStore(Paths), null, null)),
            (services, url, _) =>
            {
                Assert.Equal(Url(port), url);
                var credentials = services.GetRequiredService<CredentialService>();
                if (save) credentials.Save(credentials.Saved with
                {
                    AdapterKey = "test-local", UpstreamApiKey = "test-remote",
                    Protection = CredentialProtection.PlainText
                });
                return Task.FromResult(save);
            });
        Assert.Equal(ServerState.SetupRequired, (await server.StartAsync()).State);
        using (Listen(port)) { }
        save = true;
        Assert.Equal(ServerState.Running, (await server.StartAsync()).State);
    }

    [Fact]
    public async Task FailedRestartReleasesEveryPortAndAllowsCorrection()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var busy = Listen();
        var port = FreePort();
        SaveProfiles(port);
        await using var server = new AdapterServer(() => Builder(port));
        Assert.Equal(ServerState.Running, (await server.StartAsync()).State);
        SaveProfiles(port, Port(busy));
        var error = await server.RestartAsync();
        Assert.Equal(ServerState.Error, error.State);
        Assert.Equal(Url(Port(busy)), error.FailedAddress);
        Assert.Empty(error.Addresses);
        using (Listen(port)) { }
        busy.Stop();
        Assert.Equal(2, (await server.StartAsync()).Addresses.Length);
    }

    [Theory]
    [InlineData(CredentialProtection.PlainText, false)]
    [InlineData(CredentialProtection.WindowsDpapi, false)]
    [InlineData(CredentialProtection.WindowsDpapi, true)]
    public async Task LegacyPrimaryKeysSurviveHostRestartWithoutDirectFallback(
        CredentialProtection protection, bool environment)
    {
        if (protection == CredentialProtection.WindowsDpapi && !OperatingSystem.IsWindows()) return;
        var store = new CredentialStore(Paths);
        store.Save(new CredentialSettings
        {
            SchemaVersion = 1, Protection = protection, AdapterKey = "saved-local", UpstreamApiKey = "saved-provider"
        });
        var original = File.ReadAllBytes(store.Location);
        var port = FreePort();
        var handler = new ProbeHandler(environment ? "env-provider" : "saved-provider");
        await using var server = new AdapterServer(() => Builder(port), services =>
        {
            services.AddSingleton(new CredentialService(store, environment ? "env-local" : null,
                environment ? "env-provider" : null));
            services.AddHttpClient(DirectTransport.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
        });
        Assert.Equal(ServerState.Running, (await server.StartAsync()).State);
        _client.DefaultRequestHeaders.Authorization = new("Bearer", environment ? "env-local" : "saved-local");
        var endpoint = Url(port) + "/v1";
        using var direct = await _client.GetAsync(endpoint + "/models");
        Assert.Equal(HttpStatusCode.OK, direct.StatusCode);
        await server.Settings!.SetPrimaryRouteModeAsync(RouteMode.AdapterHost);
        Assert.Equal(ServerState.Running, (await server.RestartAsync()).State);
        var credentials = server.RunningServices!.GetRequiredService<CredentialService>();
        Assert.True(credentials.Ready);
        Assert.Equal(environment, credentials.UpstreamFromEnvironment);
        Assert.Equal(environment ? "env-provider" : "saved-provider", credentials.UpstreamKey);
        await AssertInjectedKeyRejectedAsync(endpoint);
        using var models = await _client.GetAsync(endpoint + "/models");
        using var chat = await _client.PostAsync(endpoint + "/chat/completions", new StringContent("{}"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, models.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, chat.StatusCode);
        Assert.Equal(1, handler.Calls);
        await server.Settings.SetPrimaryRouteModeAsync(RouteMode.Direct);
        using var resumed = await _client.PostAsync(endpoint + "/chat/completions", new StringContent("{}"));
        Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);
        Assert.Equal(2, handler.Calls);
        Assert.Equal(original, File.ReadAllBytes(store.Location));
    }

    [Theory]
    [InlineData(RouteMode.Direct)]
    [InlineData(RouteMode.AdapterHost)]
    public async Task MissingProviderKeyAllowsOnlyHostProbesAndLocalOperations(RouteMode route)
    {
        var store = new CredentialStore(Paths);
        var credentials = new CredentialService(store, "local-only", null);
        var port = FreePort();
        var handler = new ProbeHandler("temporary-provider");
        await using var server = new AdapterServer(() => Builder(port), services =>
        {
            services.AddSingleton(credentials);
            services.AddHttpClient(DirectTransport.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
        });
        Assert.Equal(ServerState.SetupRequired, (await server.StartAsync()).State);
        await server.Settings!.SetPrimaryRouteModeAsync(route);
        Assert.Equal(ServerState.SetupRequired, (await server.StartAsync()).State);
        using (Listen(port)) { }
        using var status = HostProtocol.CreateStatusRequest();
        Assert.Equal(HttpMethod.Get, status.Method);
        Assert.Equal(HostProtocol.StatusPath, status.RequestUri!.OriginalString);
        Assert.Empty(status.Headers);
        Assert.Null(status.Content);
        using var check = HostProtocol.CreateCheckRequest(HostOperation.Models, new("https://mock.invalid/v1/models"));
        Assert.Single(check.Headers);
        Assert.False(check.Headers.Contains(HostProtocol.KeyHeader));
        credentials.Save(credentials.Saved with { UpstreamApiKey = "temporary-provider" });
        Assert.Equal(ServerState.Running, (await server.StartAsync()).State);
        credentials.Delete(); // local key is still supplied by the environment
        _client.DefaultRequestHeaders.Authorization = new("Bearer", "local-only");
        await AssertInjectedKeyRejectedAsync(Url(port) + "/v1");
        using var health = await _client.GetAsync(Url(port) + "/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        using var models = await _client.GetAsync(Url(port) + "/v1/models");
        using var chat = await _client.PostAsync(Url(port) + "/v1/chat/completions", new StringContent("{}"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, models.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, chat.StatusCode);
        if (route == RouteMode.Direct)
            Assert.Contains("provider_credentials_unavailable", await models.Content.ReadAsStringAsync());
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyProfileModelsChatAndQuotaUseOnlyTheProfileRoute(bool dpapi)
    {
        if (dpapi && !OperatingSystem.IsWindows()) return;
        var port = FreePort();
        var manifest = Path.Combine(_root.FullName, "profiles.json");
        var local = "ADAPTER_LOCAL_" + Guid.NewGuid().ToString("N");
        var provider = "ADAPTER_PROVIDER_" + Guid.NewGuid().ToString("N");
        try
        {
            var pending = new Dictionary<string, string>();
            if (!dpapi)
            {
                Environment.SetEnvironmentVariable(local, "profile-local");
                Environment.SetEnvironmentVariable(provider, "profile-provider");
            }
            var settings = new ProfileSettings
            {
                Id = "go", Url = Url(port) + "/go/v1", UpstreamBaseUrl = "https://opencode.ai/zen/go/v1/",
                LocalKeyEnv = dpapi ? ProfileStore.AddSecret(pending, "profile-local") : local,
                KeyEnvs = [dpapi ? ProfileStore.AddSecret(pending, "profile-provider") : provider],
                Quota = QuotaSource.Go
            };
            new ProfileStore(Paths).Save([settings], pending);
            var legacy = JsonNode.Parse(File.ReadAllText(manifest))!["Profiles"]!.AsArray();
            legacy[0]!.AsObject().Remove("RouteMode");
            File.WriteAllText(manifest, legacy.ToJsonString());
            var files = Directory.GetFiles(_root.FullName, "*.bin").ToDictionary(f => f, File.ReadAllBytes);
            var handler = new ProbeHandler("profile-provider");
            await using var server = new AdapterServer(() => Builder(port), services =>
            {
                services.AddSingleton(new CredentialService(new CredentialStore(Paths), "other-local", "other-provider"));
                services.AddHttpClient(DirectTransport.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
            });
            Assert.Equal(ServerState.Running, (await server.StartAsync()).State);
            var manager = server.RunningServices!.GetRequiredService<ProfileManager>();
            Assert.Equal(RouteMode.Direct, manager.Read().Single().Settings.RouteMode);
            Assert.True(manager.SetRouteMode("go", RouteMode.AdapterHost).Succeeded);
            Assert.Equal(ServerState.Running, (await server.RestartAsync()).State);
            var live = server.RunningServices!.GetRequiredService<AdapterProfile[]>();
            var profile = Assert.Single(live);
            Assert.Equal(RouteMode.AdapterHost, profile.Settings.RouteMode);
            Assert.Equal("profile-provider", Assert.Single(profile.Keys).Secret);
            Assert.Equal(503, (await ProfileModels.LoadAsync(profile, default)).Result.HttpStatus);
            _client.DefaultRequestHeaders.Authorization = new("Bearer", "profile-local");
            using var chat = await _client.PostAsync(settings.Url + "/chat/completions", new StringContent("{}"));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, chat.StatusCode);
            using var usage = await _client.GetAsync(settings.Url + "/keys/usage");
            Assert.Equal(HttpStatusCode.OK, usage.StatusCode);
            var checks = server.RunningServices!.GetRequiredService<IProviderChecks>();
            await ProfileManager.RefreshQuotaAsync(profile, checks, default);
            await ProfileManager.RefreshQuotaAsync(profile, checks, default, 0);
            Assert.True(profile.Keys[0].Usage().Stale);
            Assert.Equal(0, handler.Calls);
            Assert.Equal(0, profile.Keys[0].Usage().Attempts);
            manager = server.RunningServices!.GetRequiredService<ProfileManager>();
            Assert.True(manager.SetRouteMode("go", RouteMode.Direct).Succeeded);
            Assert.True((await ProfileModels.LoadAsync(live[0], default)).Result.Succeeded);
            await ProfileManager.RefreshQuotaAsync(live[0], checks, default, 0);
            Assert.Equal(2, handler.Calls);
            Assert.Equal(1, handler.UsageCalls);
            Assert.All(files, file => Assert.Equal(file.Value, File.ReadAllBytes(file.Key)));
            if (!dpapi)
            {
                Environment.SetEnvironmentVariable(provider, null);
                Assert.Equal(ServerState.Error, (await server.RestartAsync()).State);
                Assert.Equal(2, handler.Calls);
            }
        }
        finally
        {
            if (!dpapi)
            {
                Environment.SetEnvironmentVariable(local, null);
                Environment.SetEnvironmentVariable(provider, null);
            }
        }
    }

    private async Task AssertInjectedKeyRejectedAsync(string endpoint)
    {
        // Keep ordinary requests free of control fields so their 503 still exercises route/key readiness.
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint + "/models");
        request.Headers.Add(HostProtocol.KeyHeader, "not-a-local-credential");
        using var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain("not-a-local-credential", await response.Content.ReadAsStringAsync());
    }

    private sealed class ProbeHandler(string expected) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public int UsageCalls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            if (request.RequestUri!.AbsoluteUri == HostProtocol.GoUsageUrl) UsageCalls++;
            Assert.Equal("Bearer " + expected, request.Headers.Authorization?.ToString());
            Assert.DoesNotContain(request.Headers, header => HostProtocol.IsReserved(header.Key));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("""{"data":[]}""", Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public async Task PrimaryRouteBlocksHostBeforeSendingAndCanBeChangedLive()
    {
        var port = FreePort();
        var handler = new PausedHandler();
        handler.Resume.SetResult();
        await using var server = new AdapterServer(() => Builder(port), services =>
        {
            services.AddSingleton(new CredentialService(new CredentialStore(Paths), "local-test", "upstream-test"));
            services.AddHttpClient(OpenCodeProxyService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
        });
        Assert.Equal(ServerState.Running, (await server.StartAsync()).State);
        var settings = server.Settings!;
        await settings.SetPrimaryRouteModeAsync(RouteMode.AdapterHost);
        _client.DefaultRequestHeaders.Authorization = new("Bearer", "local-test");
        var endpoint = Url(port) + "/v1";
        using var models = await _client.GetAsync(endpoint + "/models");
        using var chat = await _client.PostAsync(endpoint + "/chat/completions", new StringContent("{}"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, models.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, chat.StatusCode);
        Assert.Empty(handler.Keys);
        Assert.Equal(0, server.Metrics!.ActiveRequestCount);
        Assert.Equal(1, server.Metrics.HistoryCount);
        Assert.Equal(ServerState.Running, (await server.RestartAsync()).State);
        using var after = await _client.GetAsync(endpoint + "/models");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, after.StatusCode);
        Assert.Empty(handler.Keys);
        await settings.SetPrimaryRouteModeAsync(RouteMode.Direct);
        using var direct = await _client.GetAsync(endpoint + "/models");
        Assert.Equal(HttpStatusCode.TooManyRequests, direct.StatusCode);
        Assert.Single(handler.Keys);
    }

    [Fact]
    public async Task SwitchingOneRouteDuring429KeepsTheOriginalRetryAndDoesNotChangeItsNeighbour()
    {
        if (!OperatingSystem.IsWindows()) return;
        var port = FreePort();
        SaveProfiles(port);
        var first = AdapterProfiles.Load(Paths).Single().Settings;
        var second = first with { Id = "p1", Url = Url(port) + "/other/v1" };
        new ProfileStore(Paths).Save([first, second], []);
        var handler = new PausedHandler();
        await using var server = new AdapterServer(() => Builder(port), services =>
            services.AddHttpClient(OpenCodeProxyService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler));
        Assert.Equal(ServerState.Running, (await server.StartAsync()).State);
        var manager = server.RunningServices!.GetRequiredService<ProfileManager>();
        var settings = server.Settings!;
        await settings.SaveSharedAsync(settings.Shared with { PrimaryRouteMode = RouteMode.AdapterHost });
        _client.DefaultRequestHeaders.Authorization = new("Bearer", "local-test");
        var request = _client.GetAsync(first.Url + "/models");
        try
        {
            await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(manager.SetRouteMode(first.Id, RouteMode.AdapterHost).Succeeded);
            using var blocked = await _client.GetAsync(first.Url + "/models");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, blocked.StatusCode);
            using var usage = await _client.GetAsync(first.Url + "/keys/usage");
            Assert.Equal(HttpStatusCode.OK, usage.StatusCode);
            Assert.Single(handler.Keys);
        }
        finally { handler.Resume.TrySetResult(); }
        using var completed = await request;
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        Assert.Equal(["one", "two"], handler.Keys);
        using var sibling = await _client.GetAsync(second.Url + "/models");
        Assert.Equal(HttpStatusCode.OK, sibling.StatusCode);
        Assert.Equal(["one", "two", "one"], handler.Keys);
        Assert.True(manager.SetRouteMode(first.Id, RouteMode.Direct).Succeeded);
        using var resumed = await _client.GetAsync(first.Url + "/models");
        Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);
        Assert.Equal(["one", "two", "one", "two"], handler.Keys);
    }

    [Fact]
    public async Task ActiveRequestKeepsPoolAndPendingAddressAppliesOnRestart()
    {
        if (!OperatingSystem.IsWindows()) return;
        var port = FreePort();
        SaveProfiles(port);
        var handler = new PausedHandler();
        await using var server = new AdapterServer(() => Builder(port), services =>
            services.AddHttpClient(OpenCodeProxyService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler));
        Assert.Equal(ServerState.Running, (await server.StartAsync()).State);
        var next = FreePort();
        var manager = server.RunningServices!.GetRequiredService<ProfileManager>();
        var profile = manager.Read().Single().Settings;
        _client.DefaultRequestHeaders.Authorization = new("Bearer", "local-test");
        var request = _client.GetAsync(profile.Url + "/models");
        await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(manager.Save(profile.Id, new ProfileEdit("new", Url(next) + "/new/v1",
            profile.UpstreamBaseUrl, ClientMode.Auto, QuotaSource.Headers, 30, 60), null).Succeeded);
        Assert.True(manager.ChangePool(profile.Id, profile.KeyEnvs[0], PoolAction.Pin).Succeeded);
        handler.Resume.TrySetResult();
        using var response = await request;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["one", "two"], handler.Keys);
        using var limited = await _client.GetAsync(profile.Url + "/models");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal(profile.Url, server.Snapshot.Addresses.Single());
        Assert.Equal(Url(next) + "/new/v1", (await server.RestartAsync()).Addresses.Single());
        using var after = await _client.GetAsync(Url(next) + "/new/v1/models");
        Assert.Equal(HttpStatusCode.TooManyRequests, after.StatusCode);
        Assert.Equal(2, handler.Keys.Count);
    }

    [Fact]
    public async Task StopCancelsActiveChatAndCompletesAccountingOnce()
    {
        var port = FreePort();
        var handler = new PausedHandler();
        await using var server = new AdapterServer(() => Builder(port), services =>
        {
            services.AddSingleton(new CredentialService(new CredentialStore(Paths), "local-test", "upstream-test"));
            services.AddHttpClient(OpenCodeProxyService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
        });
        Assert.Equal(ServerState.Running, (await server.StartAsync()).State);
        _client.DefaultRequestHeaders.Authorization = new("Bearer", "local-test");
        using var content = new StringContent("""{"model":"demo","messages":[]}""", Encoding.UTF8, "application/json");
        var pending = _client.PostAsync(Url(port) + "/v1/chat/completions", content);
        await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, server.Metrics!.GetStatistics().ActiveRequests);
        await server.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        try { using var result = await pending; }
        catch (HttpRequestException) { /* Connection closed by Kestrel. */ }
        var stats = server.Metrics.GetStatistics();
        Assert.Equal(0, stats.ActiveRequests);
        Assert.Equal(1, stats.TotalRequests);
        Assert.Equal(1, stats.CancelledRequests);
        Assert.Equal(0, stats.TimedOutRequests);
    }

    [Fact]
    public async Task DisposalCancelsPendingSetupAndReleasesQueuedCommands()
    {
        var port = FreePort();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new AdapterServer(() => Builder(port),
            services => services.AddSingleton(new CredentialService(new CredentialStore(Paths), null, null)),
            async (_, _, token) =>
            {
                entered.SetResult();
                await Task.Delay(Timeout.Infinite, token);
                return false;
            });
        var start = server.StartAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ServerState.SetupRequired, server.Snapshot.State);
        using var cancel = new CancellationTokenSource();
        var queued = server.RestartAsync(cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        await server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        Assert.Equal(ServerState.Stopped, server.Snapshot.State);
        using var probe = Listen(port);
    }

    [Fact]
    public async Task DirectoryRemainsOwnedDuringSetupAndWhileStopped()
    {
        if (!OperatingSystem.IsWindows()) return;
        var port = FreePort();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var owner = new ApplicationInstance(() => Paths))
        {
            Assert.Equal(0, owner.ExitCode);
            var otherDirectory = Path.Combine(_root.FullName, "changed");
            await using var server = new AdapterServer(() =>
                {
                    var builder = Builder(port);
                    builder.Configuration["data-directory"] = otherDirectory;
                    return builder;
                },
                services => services.AddSingleton(new CredentialService(new CredentialStore(Paths), null, null)),
                async (_, _, token) =>
                {
                    entered.TrySetResult();
                    await cancel.Task.WaitAsync(token);
                    return false;
                }, owner.Paths);
            var start = server.StartAsync();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(Directory.Exists(otherDirectory));
            Assert.True(File.Exists(Paths.SettingsPath));
            using (var denied = new ApplicationInstance(() => Paths))
                Assert.Equal(ApplicationInstance.AlreadyRunning, denied.ExitCode);
            cancel.SetResult();
            Assert.Equal(ServerState.SetupRequired, (await start).State);
            Assert.Equal(ServerState.Stopped, (await server.StopAsync()).State);
            using var retry = new ApplicationInstance(() => Paths);
            Assert.Equal(ApplicationInstance.AlreadyRunning, retry.ExitCode);
        }
        using var next = new ApplicationInstance(() => Paths);
        Assert.Equal(0, next.ExitCode);
    }

    private sealed class PausedHandler : HttpMessageHandler
    {
        public List<string> Keys { get; } = [];
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Keys.Add(request.Headers.Authorization!.Parameter!);
            Entered.TrySetResult();
            await Resume.Task.WaitAsync(token);
            return new HttpResponseMessage(Keys.Count == 1 ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK)
                { Content = new StringContent("{}") };
        }
    }

    public void Dispose()
    {
        _client.Dispose();
        _root.Delete(true);
    }
}
