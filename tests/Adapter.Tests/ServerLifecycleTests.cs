using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Hosting;
using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Hosting;

namespace Adapter.Tests;

public sealed class ServerLifecycleTests : IDisposable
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
