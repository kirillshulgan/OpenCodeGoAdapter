using System.Net;
using System.Security.Cryptography;
using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Hosting;

namespace Adapter.Tests;

public sealed class HostConnectionServiceTests : IDisposable
{
    private const string Origin = "https://adapter.invalid:8443";
    private const string Valid = """{"version":"0.0.3","protocolVersion":1}""";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HostSettings-");
    private ApplicationPaths Paths => new(_root.FullName);
    private readonly string _device = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
    private HostConnection Draft => HostConnection.Create(Origin, _device);
    private static readonly HostPermission Chat = new(HostOperation.Chat,
        new Uri("https://provider.invalid/prefix/v1/chat/completions"));

    private sealed class Stub : HttpMessageHandler
    {
        public int Count { get; private set; }
        public Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> Reply { get; set; }
            = (r, _) => r.Method == HttpMethod.Get ? Response() : Response(204);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Count++;
            return Task.FromResult(Reply(request, token));
        }
    }

    private static HttpResponseMessage Response(int code = 200, string? source = "host", string body = Valid)
    {
        var response = new HttpResponseMessage((HttpStatusCode)code);
        if (source != null) response.Headers.Add(HostProtocol.SourceHeader, source);
        if (code != 204) response.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return response;
    }

    private WebApplication Build(Stub? stub = null, bool ready = false)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = _root.FullName });
        builder.Services.AddAdapterCore(Paths);
        builder.AddAdapterServer([]);
        builder.Services.AddSingleton(new CredentialService(new CredentialStore(Paths),
            ready ? "local-test" : null, ready ? "provider-test" : null));
        if (stub != null)
            builder.Services.AddHttpClient(HostConnectionService.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => stub);
        return builder.Build();
    }

    [Fact]
    public async Task NamedClientHasNoSharedSecretsLoggersRedirectsOrTlsOverride()
    {
        await using var app = Build();
        using var client = app.Services.GetRequiredService<IHttpClientFactory>()
            .CreateClient(HostConnectionService.HttpClientName);
        Assert.Null(client.BaseAddress);
        Assert.Null(client.DefaultRequestHeaders.Authorization);
        Assert.False(client.DefaultRequestHeaders.Contains(HostProtocol.KeyHeader));
        var handler = app.Services.GetRequiredService<IHttpMessageHandlerFactory>()
            .CreateHandler(HostConnectionService.HttpClientName);
        while (handler is DelegatingHandler outer)
        {
            Assert.DoesNotContain("Logging", outer.GetType().Name);
            handler = outer.InnerHandler!;
        }
        var sockets = Assert.IsType<SocketsHttpHandler>(handler);
        Assert.False(sockets.AllowAutoRedirect || sockets.UseCookies || sockets.UseProxy);
        Assert.Equal(DecompressionMethods.None, sockets.AutomaticDecompression);
        Assert.Equal(TimeSpan.Zero, sockets.PooledConnectionLifetime);
        Assert.Null(sockets.SslOptions.RemoteCertificateValidationCallback);
    }

    [Fact]
    public async Task BeforeSetupChecksOnlyExactOperationsWithDeviceAuthorization()
    {
        var permissions = new HostPermission[]
        {
            new(HostOperation.Models, new Uri("https://provider.invalid/prefix/v1/models")),
            Chat, new(HostOperation.GoUsage, UpstreamTarget.Build(HostOperation.GoUsage))
        };
        var stub = new Stub();
        stub.Reply = (request, _) =>
        {
            Assert.True(request.Headers.Authorization?.Parameter == _device);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Null(request.Content);
            Assert.False(request.Headers.Contains(HostProtocol.KeyHeader));
            Assert.Equal(HttpVersionPolicy.RequestVersionExact, request.VersionPolicy);
            if (stub.Count == 1)
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal(Origin + "/host/v1/status", request.RequestUri!.AbsoluteUri);
                Assert.False(request.Headers.Contains(HostProtocol.TargetHeader));
                return Response();
            }
            var permission = permissions[stub.Count - 2];
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(Origin + HostProtocol.Route(permission.Operation).CheckPath, request.RequestUri!.AbsoluteUri);
            Assert.Equal(permission.Target.AbsoluteUri, Assert.Single(request.Headers.GetValues(HostProtocol.TargetHeader)));
            return Response(204);
        };
        await using var app = Build(stub);
        Assert.False(app.CheckReadiness());
        var service = app.Services.GetRequiredService<HostConnectionService>();
        Assert.Equal(0, stub.Count);
        var result = await service.CheckAsync(Draft, permissions, default);
        Assert.Equal(HostCheckStatus.Success, result.Status);
        Assert.Equal(4, stub.Count);
        Assert.Null(service.Current);
        Assert.Null(service.CaptureTransport());
        Assert.False(app.CheckReadiness());
        Assert.False(File.Exists(Paths.HostConnectionPath));
    }

    [Theory]
    [InlineData(200, null, Valid, HostCheckStatus.InvalidResponse)]
    [InlineData(200, "provider", Valid, HostCheckStatus.InvalidResponse)]
    [InlineData(200, "host, host", Valid, HostCheckStatus.InvalidResponse)]
    [InlineData(200, "host", "{}", HostCheckStatus.InvalidResponse)]
    [InlineData(200, "host", "not-json", HostCheckStatus.InvalidResponse)]
    [InlineData(200, "host", "{\"version\":\"\\uD800\",\"protocolVersion\":1}", HostCheckStatus.InvalidResponse)]
    [InlineData(200, "host", "{\"version\":\"x\"}", HostCheckStatus.InvalidResponse)]
    [InlineData(200, "host", "{\"version\":\"x\",\"protocolVersion\":2}", HostCheckStatus.Incompatible)]
    [InlineData(200, "host", "{\"version\":\"x\",\"protocolVersion\":1,\"protocolVersion\":1}", HostCheckStatus.InvalidResponse)]
    [InlineData(204, "host", Valid, HostCheckStatus.InvalidResponse)]
    [InlineData(302, "host", Valid, HostCheckStatus.InvalidResponse)]
    [InlineData(401, "host", Valid, HostCheckStatus.Unauthorized)]
    public async Task InvalidStatusNeverProceedsToCheck(int code, string? source, string json, HostCheckStatus expected)
    {
        var stub = new Stub { Reply = (_, _) => Response(code, source, json) };
        await using var app = Build(stub);
        var service = app.Services.GetRequiredService<HostConnectionService>();
        Assert.Equal(expected, (await service.CheckAsync(Draft, [Chat], default)).Status);
        Assert.Equal(1, stub.Count);
        Assert.Null(service.Current);
    }

    [Fact]
    public async Task MismatchedOperationDoesNotSendTarget()
    {
        var stub = new Stub();
        await using var app = Build(stub);
        var service = app.Services.GetRequiredService<HostConnectionService>();
        var result = await service.CheckAsync(Draft, [new(HostOperation.Models, Chat.Target)], default);
        Assert.Equal(new HostCheckResult(HostCheckStatus.InvalidTarget, HostOperation.Models), result);
        Assert.Equal(1, stub.Count);
    }

    [Fact]
    public async Task InvalidCheckAndTransportFailuresReturnOnlySafeResults()
    {
        var stub = new Stub();
        await using var app = Build(stub);
        var service = app.Services.GetRequiredService<HostConnectionService>();
        foreach (var code in new[] { 200, 204, 403 })
        {
            stub.Reply = (r, _) => r.Method == HttpMethod.Get ? Response() :
                Response(code, code == 204 ? "provider" : "host", _device);
            var result = await service.CheckAsync(Draft, [Chat], default);
            Assert.Equal(HostOperation.Chat, result.Operation);
            Assert.Equal(code == 403 ? HostCheckStatus.Forbidden : HostCheckStatus.InvalidResponse, result.Status);
            var leaked = result.ToString().Contains(_device, StringComparison.Ordinal);
            Assert.False(leaked);
        }
        stub.Reply = (_, _) => Response(body: Valid.PadRight(4097));
        Assert.Equal(HostCheckStatus.InvalidResponse, (await service.CheckAsync(Draft, [], default)).Status);
        stub.Reply = (_, _) => throw new HttpRequestException(_device);
        Assert.Equal(HostCheckStatus.Unreachable, (await service.CheckAsync(Draft, [], default)).Status);
        stub.Reply = (_, _) => throw new TaskCanceledException(_device);
        Assert.Equal(HostCheckStatus.Timeout, (await service.CheckAsync(Draft, [], default)).Status);
        Assert.Equal(9, stub.Count);
    }

    [Fact]
    public async Task OnlyACommittedGenerationReplacesTheWorkingPair()
    {
        if (!OperatingSystem.IsWindows()) return;
        var stub = new Stub();
        await using var app = Build(stub);
        var service = app.Services.GetRequiredService<HostConnectionService>();
        var changes = 0;
        service.SettingsChanged += () => changes++;
        var first = Draft;
        Assert.Equal(HostCheckStatus.Success, (await service.SaveAsync(first, [], default)).Status);
        var prior = File.ReadAllText(Paths.HostConnectionPath);
        var other = HostConnection.Create("https://next.invalid", _device);
        Assert.Equal(HostCheckStatus.NewTokenRequired, (await service.CheckAsync(other, [], default)).Status);
        Assert.Equal(HostCheckStatus.NewTokenRequired, (await service.SaveAsync(other, [], default)).Status);
        Assert.Equal(1, stub.Count);
        var replacement = HostConnection.Create("https://next.invalid", Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        stub.Reply = (_, _) => Response(body: """{"version":"4","protocolVersion":2}""");
        Assert.Equal(HostCheckStatus.Incompatible, (await service.SaveAsync(replacement, [], default)).Status);
        stub.Reply = (r, _) => r.Method == HttpMethod.Get ? Response() : Response(403);
        Assert.Equal(HostCheckStatus.Forbidden, (await service.SaveAsync(replacement, [Chat], default)).Status);
        using var cancel = new CancellationTokenSource();
        stub.Reply = (_, _) => { cancel.Cancel(); return Response(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.SaveAsync(replacement, [], cancel.Token));
        stub.Reply = (r, _) =>
        {
            Assert.False(r.Headers.Authorization?.Parameter == _device);
            return Response();
        };
        using (File.Open(Paths.HostConnectionPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Equal(HostCheckStatus.StorageFailed, (await service.SaveAsync(replacement, [], default)).Status);
        Assert.Equal(prior, File.ReadAllText(Paths.HostConnectionPath));
        Assert.Single(_root.GetFiles("dpapi_host_*.bin"));
        Assert.Empty(_root.GetFiles("*.tmp"));
        Assert.Same(first, service.Current);
        Assert.Equal(1, changes);
        Assert.Equal(HostCheckStatus.Success, (await service.SaveAsync(replacement, [], default)).Status);
        Assert.Equal(2, changes);
        Assert.Single(_root.GetFiles("dpapi_host_*.bin"));
        await using var restarted = Build();
        var restored = restarted.Services.GetRequiredService<HostConnectionService>();
        Assert.Equal(replacement.Revision, restored.Current!.Revision);
        Assert.Equal(replacement.Address, restored.Current.Address);
        Assert.True(restored.Activity.Configured);
        Assert.Null(restored.Activity.Last);
    }

    [Fact]
    public async Task OverviewUsesOnlySavedObservationsAndDistinguishesProviderAndHost()
    {
        if (!OperatingSystem.IsWindows()) return;
        var stub = new Stub();
        await using var app = Build(stub, ready: true);
        var service = app.Services.GetRequiredService<HostConnectionService>();
        var view = app.Services.GetRequiredService<RouteOverview>();
        var language = app.Services.GetRequiredService<LocalizationService>();
        var first = Draft;
        Assert.Contains(language["Route.Host.Missing"], view.HostStatus);
        Assert.Equal(0, stub.Count);
        Assert.Equal(HostCheckStatus.Success, (await service.SaveAsync(first, [], default)).Status);
        var saved = service.Activity;
        stub.Reply = (_, _) => Response(401);
        Assert.Equal(HostCheckStatus.Unauthorized, (await service.CheckAsync(Draft, [], default)).Status);
        Assert.Same(saved, service.Activity);
        var input = new UpstreamRequest
        {
            RouteMode = RouteMode.AdapterHost, Operation = HostOperation.Models,
            Target = new Uri("https://provider.invalid/v1/models")
        };
        var transport = service.CaptureTransport()!;
        foreach (var (source, code, expected) in new[]
        {
            ("host", 401, "Unauthorized"), ("host", 403, "Forbidden"), ("host", 502, "Error"),
            ("provider", 401, "Responded"), ("provider", 429, "Responded")
        })
        {
            stub.Reply = (_, _) => Response(code, source, _device);
            using var response = (await transport.SendOnceAsync(input, "synthetic-provider", default)).Response;
            Assert.Contains(language["Route.Host." + expected], view.HostStatus);
        }
        stub.Reply = (_, _) => throw new HttpRequestException(_device);
        await Assert.ThrowsAsync<HttpRequestException>(() => transport.SendOnceAsync(input, "synthetic-provider", default));
        var offline = service.Activity;
        Assert.Contains(language["Route.Host.Unreachable"], view.HostStatus);
        using var cancel = new CancellationTokenSource();
        stub.Reply = (_, _) => { cancel.Cancel(); return Response(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.CheckAsync(first, [], cancel.Token));
        Assert.Same(offline, service.Activity);
        Assert.Equal(RouteMode.Direct, Assert.Single(view.Capture().Endpoints).Mode);
        var json = JsonSerializer.Serialize(view.Capture());
        Assert.DoesNotContain(_device, json);
        Assert.DoesNotContain(Origin, json);
        Assert.DoesNotContain("provider-test", json);
        Assert.Equal(9, stub.Count);
    }

    [Fact]
    public async Task OverviewCountsLiveRoutesWithoutShowingDisabledOrTreatingInvalidAsDirect()
    {
        var stub = new Stub();
        await using var app = Build(stub, ready: true);
        var view = app.Services.GetRequiredService<RouteOverview>();
        var options = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<OpenCodeAdapterOptions>>().Value;
        AdapterProfile Profile(int port, RouteMode mode, bool enabled = true) => new(new ProfileSettings
        {
            Url = $"http://127.0.0.1:{port}/v1", RouteMode = mode, Enabled = enabled,
            UpstreamBaseUrl = "https://provider.invalid/", LocalKeyEnv = "local", KeyEnvs = ["remote"]
        }, "local-test", []);
        options.UseProfiles([Profile(5101, RouteMode.Direct), Profile(5102, RouteMode.AdapterHost),
            Profile(5103, RouteMode.Direct, false), Profile(5104, RouteMode.Invalid)]);
        var result = view.Capture(2);
        Assert.Equal(3, result.Total);
        Assert.Equal([RouteMode.Direct, RouteMode.AdapterHost], result.Endpoints.Select(e => e.Mode));
        var language = app.Services.GetRequiredService<LocalizationService>();
        Assert.Contains(language.Format("Route.Blocked", 1), result.Counts);
        Assert.Equal(language["Route.Direct"], result.Endpoints[0].Label);
        Assert.Equal(language["Route.SetupRequired"], result.Endpoints[1].Label);
        Assert.Contains(language.Format("Route.Counts", 1, 1), result.Counts);
        Assert.Equal(language["Route.Invalid"], view.Capture().Endpoints.Last().Label);
        Volatile.Write(ref options.Profiles[0], Profile(5101, RouteMode.AdapterHost));
        Assert.Contains(language.Format("Route.Counts", 0, 2), view.Capture(0).Counts);
        Assert.Equal(0, stub.Count);
    }

    [Fact]
    public async Task CapturedTransportKeepsItsCommittedOriginAndTokenAcrossReplacement()
    {
        if (!OperatingSystem.IsWindows()) return;
        var stub = new Stub();
        await using var app = Build(stub);
        var service = app.Services.GetRequiredService<HostConnectionService>();
        var first = Draft;
        var nextToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var next = HostConnection.Create("https://next.invalid", nextToken);
        var input = new UpstreamRequest
        {
            RouteMode = RouteMode.AdapterHost, Operation = HostOperation.Models,
            Target = new Uri("https://provider.invalid/v1/models")
        };
        var attempts = 0;
        stub.Reply = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == HostProtocol.StatusPath)
            {
                Assert.False(request.Headers.Contains(HostProtocol.KeyHeader));
                return Response();
            }
            attempts++;
            var current = attempts == 3;
            Assert.Equal(new Uri(current ? next.Address : first.Address, "/host/v1/models"), request.RequestUri);
            Assert.True(request.Headers.Authorization?.Parameter == (current ? nextToken : _device));
            Assert.True(request.Headers.GetValues(HostProtocol.KeyHeader).SequenceEqual(["synthetic-provider"]));
            return Response(attempts == 1 ? 429 : 200, "provider", "{}");
        };

        Assert.Equal(HostCheckStatus.Success, (await service.SaveAsync(first, [], default)).Status);
        var captured = Assert.IsType<AdapterHostTransport>(service.CaptureTransport());
        using var limited = (await captured.SendOnceAsync(input, "synthetic-provider", default)).Response;
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal(1, attempts);
        Assert.Equal(HostCheckStatus.Success, (await service.SaveAsync(next, [], default)).Status);
        var latest = Assert.IsType<AdapterHostTransport>(service.CaptureTransport());
        Assert.Equal(first.Revision, captured.ConnectionRevision);
        Assert.Equal(next.Revision, latest.ConnectionRevision);
        var afterReplacement = service.Activity;
        using var previous = (await captured.SendOnceAsync(input, "synthetic-provider", default)).Response;
        Assert.Same(afterReplacement, service.Activity);
        using var current = (await latest.SendOnceAsync(input, "synthetic-provider", default)).Response;
        Assert.NotSame(afterReplacement, service.Activity);
        Assert.Equal(3, attempts);
        Assert.Equal(5, stub.Count); // Two explicit saves, three sends, no automatic checks.
    }

    [Fact]
    public async Task BrokenHostConfigurationDoesNotBlockDirectOrGetOverwritten()
    {
        File.WriteAllText(Paths.HostConnectionPath, "{");
        var stub = new Stub();
        await using var app = Build(stub, ready: true);
        var service = app.Services.GetRequiredService<HostConnectionService>();
        Assert.True(service.ReadFailed);
        Assert.Null(service.Current);
        Assert.Null(service.CaptureTransport());
        Assert.True(app.CheckReadiness());
        using var direct = app.Services.GetRequiredService<IHttpClientFactory>().CreateClient(DirectTransport.HttpClientName);
        Assert.NotNull(direct.BaseAddress);
        Assert.NotEqual(HostCheckStatus.Success, (await service.SaveAsync(Draft, [], default)).Status);
        Assert.Equal("{", File.ReadAllText(Paths.HostConnectionPath));
        Assert.Equal(0, stub.Count);
    }

    public void Dispose() => _root.Delete(true);
}
