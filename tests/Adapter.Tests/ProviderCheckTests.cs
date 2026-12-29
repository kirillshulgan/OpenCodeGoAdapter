using System.Net;
using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Hosting;

namespace Adapter.Tests;

public sealed partial class ServerLifecycleTests
{
    private const string UsageJson = """
        {"usage":{
          "rolling":{"percent":24,"status":"ok","resetsAt":"2030-01-01T10:00:00Z"},
          "weekly":{"percent":30,"status":"ok","resetsAt":"2030-01-02T10:00:00Z"},
          "monthly":{"percent":80,"status":"ok","resetsAt":"2030-01-03T10:00:00Z"}}}
        """;

    private static AdapterProfile GoProfile(RouteMode mode) => new(new ProfileSettings
    {
        Url = "http://127.0.0.1:5150/go/v1", UpstreamBaseUrl = "https://opencode.ai/zen/go/v1/",
        Quota = QuotaSource.Go, RouteMode = mode, LocalKeyEnv = "LOCAL",
        KeyEnvs = ["A", "B", "C"], DisabledKeys = ["B"]
    }, "local-test", [new("first"), new("disabled"), new("last")]);

    [Theory]
    [InlineData(RouteMode.Direct)]
    [InlineData(RouteMode.AdapterHost)]
    public async Task ModelCheckAndGoUseOnlyTheSelectedClientAndEligibleSlots(RouteMode mode)
    {
        bool remote = mode == RouteMode.AdapterHost;
        if (remote && !OperatingSystem.IsWindows()) return;
        var port = FreePort();
        var credentials = new CredentialService(new CredentialStore(Paths), "local-test", "primary");
        var selected = new RemoteHandler
        {
            Work = (request, call, _) =>
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                var target = call == 1 ? "https://provider.invalid/custom/v1/models" : UpstreamTarget.GoUsageUrl;
                string key = call switch { 1 => "primary", 2 => "last", _ => "first" };
                if (remote)
                {
                    Assert.Equal(OriginalHost + (call == 1 ? "/host/v1/models" : "/host/v1/usage"),
                        request.RequestUri!.AbsoluteUri);
                    Assert.True(request.Headers.Authorization?.Parameter == new string('a', 64));
                    Assert.Equal(target, Assert.Single(request.Headers.GetValues(HostProtocol.TargetHeader)));
                    Assert.True(request.Headers.GetValues(HostProtocol.KeyHeader).SequenceEqual([key]));
                }
                else
                {
                    Assert.Equal(target, request.RequestUri!.AbsoluteUri);
                    Assert.True(request.Headers.Authorization?.Parameter == key);
                    Assert.DoesNotContain(request.Headers, h => HostProtocol.IsReserved(h.Key));
                }
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = call == 1 ? new StringContent("not read") : new StringContent(UsageJson)
                };
                if (remote) response.Headers.Add(HostProtocol.SourceHeader, "provider");
                return Task.FromResult(response);
            }
        };
        var rejected = new RemoteHandler { Work = (_, _, _) => throw new Xunit.Sdk.XunitException("Wrong route") };
        await using var server = new AdapterServer(() => Builder(port), services =>
        {
            services.AddSingleton(credentials);
            services.PostConfigure<OpenCodeAdapterOptions>(o => o.UpstreamBaseUrl = "https://provider.invalid/custom/v1/");
            services.AddHttpClient(DirectTransport.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => remote ? rejected : selected);
            services.AddHttpClient(HostConnectionService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => remote ? selected : rejected);
        });
        Assert.Equal(ServerState.Running, (await server.StartAsync()).State);
        var checks = server.RunningServices!.GetRequiredService<IProviderChecks>();
        if (remote)
        {
            var missing = await ConnectionCheck.CheckModelsAsync(mode, credentials, checks, default);
            Assert.Equal(OperationStatus.HostUnavailable, missing.Status);
            Assert.Equal(0, selected.Calls);
            await SaveHostAsync(server, OriginalHost, 'a');
        }
        var models = await ConnectionCheck.CheckModelsAsync(mode, credentials, checks, default);
        Assert.Equal(200, models.HttpStatus);
        var profile = GoProfile(mode);
        foreach (var settings in new[] { profile.Settings with { Quota = QuotaSource.Headers },
            profile.Settings with { Enabled = false }, profile.Settings with { RouteMode = RouteMode.Invalid } })
            await ProfileManager.RefreshQuotaAsync(new(settings, profile.LocalKey, profile.Keys), checks, default);
        await ProfileManager.RefreshQuotaAsync(profile, checks, default, 1);
        await ProfileManager.RefreshQuotaAsync(profile, checks, default, 4);
        Assert.Equal(1, selected.Calls);
        await ProfileManager.RefreshQuotaAsync(profile, checks, default, 2);
        Assert.Null(profile.Keys[0].Usage().Quota);
        Assert.Equal(76, profile.Keys[2].Usage().Quota!.Windows[0].Remaining);
        await ProfileManager.RefreshQuotaAsync(profile, checks, default);
        await ProfileManager.RefreshQuotaAsync(profile, checks, default);
        Assert.Equal(20, profile.Keys[0].Usage().Quota!.Windows[2].Remaining);
        Assert.Null(profile.Keys[1].Usage().Quota);
        Assert.All(profile.Keys, k => Assert.Equal(0, k.Usage().Attempts));
        Assert.Equal(3, selected.Calls);
        Assert.Equal(0, rejected.Calls);
        Assert.Empty(server.Metrics!.GetRecentRequests());
    }

    [Theory]
    [InlineData("host", 401, 502)]
    [InlineData("host", 429, 429)]
    [InlineData("host", 504, 504)]
    [InlineData("provider", 401, 401)]
    [InlineData("unknown", 200, null)]
    public async Task HostCheckErrorsNeverUseDirectOrReplaceExistingUsage(string source, int status, int? expected)
    {
        if (!OperatingSystem.IsWindows()) return;
        var port = FreePort();
        var credentials = new CredentialService(new CredentialStore(Paths), "local-test", "primary");
        var direct = new ProbeHandler("primary");
        var host = new RemoteHandler
        {
            Work = (_, _, _) =>
            {
                var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(UsageJson) };
                response.Headers.Add(HostProtocol.SourceHeader, source);
                return Task.FromResult(response);
            }
        };
        await using var server = new AdapterServer(() => Builder(port), services =>
        {
            services.AddSingleton(credentials);
            services.PostConfigure<OpenCodeAdapterOptions>(o => o.UpstreamBaseUrl = "https://provider.invalid/v1/");
            services.AddHttpClient(DirectTransport.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => direct);
            services.AddHttpClient(HostConnectionService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => host);
        });
        Assert.Equal(ServerState.Running, (await server.StartAsync()).State);
        await SaveHostAsync(server, OriginalHost, 'a');
        var checks = server.RunningServices!.GetRequiredService<IProviderChecks>();
        var models = await ConnectionCheck.CheckModelsAsync(RouteMode.AdapterHost, credentials, checks, default);
        Assert.False(models.Succeeded);
        Assert.Equal(expected, models.HttpStatus);
        var profile = GoProfile(RouteMode.AdapterHost);
        var key = profile.Keys[0];
        using var previous = JsonDocument.Parse(UsageJson);
        key.ApplyGo(previous.RootElement, DateTimeOffset.UtcNow.AddMinutes(-5));
        var before = key.Usage();
        await ProfileManager.RefreshQuotaAsync(profile, checks, default, 0);
        await ProfileManager.RefreshQuotaAsync(profile, checks, default, 0);
        Assert.Equal(before with { Stale = true }, key.Usage());
        Assert.Equal(2, host.Calls);
        Assert.Equal(0, direct.Calls);
    }

    private sealed class UsageRead(ProviderRead read) : IProviderChecks
    {
        public int Captures;
        public ProviderRead Capture(RouteMode mode, HostOperation operation)
        {
            Assert.Equal(RouteMode.AdapterHost, mode);
            Assert.Equal(HostOperation.GoUsage, operation);
            Captures++;
            return read;
        }
    }

    private sealed class ChunkedUsage(byte[] data) : HttpContent
    {
        public bool Released;
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(data.AsMemory(0, 1024));
            await stream.WriteAsync(data.AsMemory(1024));
        }
        protected override void Dispose(bool disposing) { Released = true; base.Dispose(disposing); }
    }

    [Theory]
    [InlineData(65536, false)]
    [InlineData(65537, false)]
    [InlineData(65537, true)]
    public async Task GoEnforcesBodyLimitWithOrWithoutDeclaredLength(int size, bool declared)
    {
        var profile = GoProfile(RouteMode.AdapterHost);
        var content = new ChunkedUsage(Encoding.UTF8.GetBytes(UsageJson.PadRight(size)));
        if (declared) content.Headers.ContentLength = size;
        var checks = new UsageRead((_, _) => Task.FromResult(new HttpResponseMessage { Content = content }));
        await ProfileManager.RefreshQuotaAsync(profile, checks, default, 0);
        Assert.True(content.Released);
        var usage = profile.Keys[0].Usage();
        Assert.Equal(size > 65536, usage.Stale);
        Assert.Equal(size == 65536, usage.Quota != null);
    }

    [Fact]
    public async Task GoDeadlineAlsoBoundsBodyAfterHeaders()
    {
        var profile = GoProfile(RouteMode.AdapterHost);
        var content = new StalledUsage();
        var checks = new UsageRead((_, _) => Task.FromResult(new HttpResponseMessage { Content = content }));
        await ProfileManager.RefreshQuotaAsync(profile, checks, default, 0).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(content.Cancelled);
        Assert.True(profile.Keys[0].Usage().Stale);
    }

    private sealed class StalledUsage : HttpContent
    {
        public bool Cancelled;
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new Xunit.Sdk.XunitException("Body read without a deadline.");
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context,
            CancellationToken token)
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { Cancelled = token.IsCancellationRequested; }
        }
    }

    [Fact]
    public async Task GoCapturesOneRouteForAllSlotsAndCoalescesConcurrentRefreshes()
    {
        var profile = GoProfile(RouteMode.AdapterHost);
        var calls = 0;
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = new UsageRead(async (_, token) =>
        {
            Interlocked.Increment(ref calls);
            await resume.Task.WaitAsync(token);
            return new HttpResponseMessage { Content = new StringContent(UsageJson) };
        });
        var first = ProfileManager.RefreshQuotaAsync(profile, checks, default);
        Assert.Equal(1, checks.Captures);
        var second = ProfileManager.RefreshQuotaAsync(profile, checks, default);
        resume.SetResult();
        await Task.WhenAll(first, second);
        Assert.Equal(2, calls);
        Assert.NotNull(profile.Keys[0].Usage().Quota);
        Assert.NotNull(profile.Keys[2].Usage().Quota);
    }

    [Fact]
    public async Task GoPropagatesCallerCancellationWithoutMarkingQuotaStale()
    {
        var profile = GoProfile(RouteMode.AdapterHost);
        using var cancel = new CancellationTokenSource();
        var checks = new UsageRead((_, token) =>
        {
            cancel.Cancel();
            return Task.FromCanceled<HttpResponseMessage>(token);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ProfileManager.RefreshQuotaAsync(profile, checks, cancel.Token, 0));
        Assert.False(profile.Keys[0].Usage().Stale);
    }
}
