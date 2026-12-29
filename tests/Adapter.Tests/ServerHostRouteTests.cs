using System.Net;
using Microsoft.Extensions.Options;
using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Hosting;

namespace Adapter.Tests;

public sealed partial class ServerLifecycleTests
{
    private const string OriginalHost = "https://first.invalid";
    private const string ReplacementHost = "https://second.invalid";
    private const string ChatBody = """{ "messages":[{"role":"user","content":"тест"}], "stream":true }""";

    private sealed class RemoteHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public required Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>> Work { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath == HostProtocol.StatusPath)
            {
                var status = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"version":"test","protocolVersion":1}""")
                };
                status.Headers.Add(HostProtocol.SourceHeader, "host");
                return Task.FromResult(status);
            }
            return Work(request, ++Calls, token);
        }
    }

    private static async Task SaveHostAsync(AdapterServer server, string address, char digit)
    {
        var service = server.RunningServices!.GetRequiredService<HostConnectionService>();
        var result = await service.SaveAsync(HostConnection.Create(address, new string(digit, 64)), [], default);
        Assert.Equal(HostCheckStatus.Success, result.Status);
    }

    [Fact]
    public async Task MixedProfilesKeepRemoteRetryOnTheOriginalRouteAndReleaseEachKey()
    {
        if (!OperatingSystem.IsWindows()) return;
        var port = FreePort();
        SaveProfiles(port);
        var first = AdapterProfiles.Load(Paths).Single().Settings;
        var remote = first with { RouteMode = RouteMode.AdapterHost, Compatibility = ClientMode.OpenCode };
        var direct = first with { Id = "p1", Url = Url(port) + "/direct/v1" };
        new ProfileStore(Paths).Save([remote, direct], []);
        var local = new ProbeHandler("one");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? session = null;
        const string events = "data: {\"choices\":[]}\n\ndata: [DONE]\n\n";
        var host = new RemoteHandler
        {
            Work = async (request, call, token) =>
            {
                Assert.Equal(OriginalHost + "/host/v1/chat/completions", request.RequestUri!.AbsoluteUri);
                Assert.True(request.Headers.Authorization?.Parameter == new string('a', 64));
                Assert.True(request.Headers.GetValues(HostProtocol.KeyHeader).SequenceEqual([call == 1 ? "one" : "two"]));
                Assert.Equal("https://example.invalid/v1/chat/completions",
                    Assert.Single(request.Headers.GetValues(HostProtocol.TargetHeader)));
                Assert.Equal(Encoding.UTF8.GetBytes(ChatBody), await request.Content!.ReadAsByteArrayAsync(token));
                var id = Assert.Single(request.Headers.GetValues("x-opencode-session"));
                Assert.True(Guid.TryParse(id, out _));
                session ??= id;
                Assert.Equal(session, id);
                if (call == 1)
                {
                    entered.TrySetResult();
                    await resume.Task.WaitAsync(token);
                }
                var response = new HttpResponseMessage(call == 1 ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK)
                {
                    Content = new StringContent(call == 1 ? "discard" : events, Encoding.UTF8, "text/event-stream")
                };
                response.Headers.Add(HostProtocol.SourceHeader, "provider");
                return response;
            }
        };
        await using var server = new AdapterServer(() => Builder(port), services =>
        {
            services.AddHttpClient(DirectTransport.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => local);
            services.AddHttpClient(HostConnectionService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => host);
        });
        Assert.Equal(ServerState.Running, (await server.StartAsync()).State);
        await SaveHostAsync(server, OriginalHost, 'a');
        var profiles = server.RunningServices!.GetRequiredService<AdapterProfile[]>();
        var keys = profiles[0].Keys;
        _client.DefaultRequestHeaders.Authorization = new("Bearer", "local-test");
        var chat = _client.PostAsync(remote.Url + "/chat/completions", new StringContent(ChatBody));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, keys[0].Usage().Active);
            using var sibling = await _client.GetAsync(direct.Url + "/models");
            Assert.Equal(HttpStatusCode.OK, sibling.StatusCode);
            using var usage = await _client.GetAsync(remote.Url + "/keys/usage");
            Assert.Equal(HttpStatusCode.OK, usage.StatusCode);
            Assert.Equal(1, host.Calls);
            var connection = server.RunningServices!.GetRequiredService<HostConnectionService>();
            var previous = connection.Current;
            var denied = await connection.SaveWhenIdleAsync(
                HostConnection.Create(ReplacementHost, new string('b', 64)), [], default);
            Assert.Equal(HostCheckStatus.ActiveRequests, denied.Status);
            Assert.Same(previous, connection.Current);
            Assert.Equal(previous!.Revision, new HostConnectionStore(Paths).Load()!.Revision);
            Assert.True(server.RunningServices!.GetRequiredService<ProfileManager>()
                .SetRouteMode(remote.Id, RouteMode.Direct).Succeeded);
            await SaveHostAsync(server, ReplacementHost, 'b');
        }
        finally { resume.TrySetResult(); }
        using var completed = await chat;
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        Assert.Equal(events, await completed.Content.ReadAsStringAsync());
        Assert.DoesNotContain(completed.Headers, h => HostProtocol.IsReserved(h.Key));
        Assert.Equal(2, host.Calls);
        Assert.Equal(1, local.Calls);
        Assert.Equal(1, keys[0].Usage().RateLimited);
        Assert.Equal(0, keys[1].Usage().Errors);
        Assert.All(keys, key =>
        {
            Assert.Equal(1, key.Usage().Attempts);
            Assert.Equal(0, key.Usage().Active);
        });
        Assert.Equal(0, server.Metrics!.ActiveRequestCount);
        var recorded = Assert.Single(server.Metrics.GetRecentRequests());
        Assert.True(recorded.IsStreaming);
        Assert.Equal(RouteMode.Direct, profiles[0].Settings.RouteMode);
        Assert.Equal(RouteMode.AdapterHost, recorded.Route);
        Assert.Equal(RouteMode.AdapterHost, recorded.ToLogData().Route);
    }

    // Hold the very first body read, after endpoint selection but before session resolution.
    private sealed class ReadGate : IStartupFilter
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, run) =>
            {
                if (context.Request.Method == "POST")
                    context.Request.Body = new PausedRead(context.Request.Body, this);
                await run(context);
            });
            next(app);
        };

        private sealed class PausedRead(Stream inner, ReadGate gate) : Stream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
            {
                gate.Entered.TrySetResult();
                await gate.Resume.Task.WaitAsync(token);
                return await inner.ReadAsync(buffer, token);
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() => throw new NotSupportedException();
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    [Fact]
    public async Task PrimaryCapturesHostAndTargetBeforeBodyReadAndUsesNewSettingsOnlyOnNextRequest()
    {
        if (!OperatingSystem.IsWindows()) return;
        var gate = new ReadGate();
        var port = FreePort();
        var local = new ProbeHandler("primary-provider");
        var host = new RemoteHandler
        {
            Work = (request, call, _) =>
            {
                Assert.True(request.Headers.GetValues(HostProtocol.KeyHeader).SequenceEqual(["primary-provider"]));
                Assert.True(request.Headers.Authorization?.Parameter == new string(call == 1 ? 'a' : 'b', 64));
                Assert.Equal(call == 1 ? OriginalHost + "/host/v1/chat/completions" : ReplacementHost + "/host/v1/models",
                    request.RequestUri!.AbsoluteUri);
                Assert.Equal(call == 1 ? "https://provider.invalid/first/chat/completions" :
                    "https://provider.invalid/next/models", Assert.Single(request.Headers.GetValues(HostProtocol.TargetHeader)));
                var response = new HttpResponseMessage(HttpStatusCode.Unauthorized)
                    { Content = new StringContent("private-host-message") };
                response.Headers.Add(HostProtocol.SourceHeader, "host");
                return Task.FromResult(response);
            }
        };
        await using var server = new AdapterServer(() => Builder(port), services =>
        {
            services.AddSingleton<IStartupFilter>(gate);
            services.AddSingleton(new CredentialService(new CredentialStore(Paths), "local-test", "primary-provider"));
            services.PostConfigure<OpenCodeAdapterOptions>(o => o.UpstreamBaseUrl = "https://provider.invalid/first/");
            services.AddHttpClient(DirectTransport.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => local);
            services.AddHttpClient(HostConnectionService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => host);
        });
        Assert.Equal(ServerState.Running, (await server.StartAsync()).State);
        await SaveHostAsync(server, OriginalHost, 'a');
        await server.Settings!.SetPrimaryRouteModeAsync(RouteMode.AdapterHost);
        _client.DefaultRequestHeaders.Authorization = new("Bearer", "local-test");
        var endpoint = Url(port) + "/v1";
        var chat = _client.PostAsync(endpoint + "/chat/completions", new StringContent(ChatBody));
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var service = server.RunningServices!.GetRequiredService<HostConnectionService>();
            Assert.Equal(HostCheckStatus.ActiveRequests, (await service.SaveWhenIdleAsync(
                HostConnection.Create(ReplacementHost, new string('b', 64)), [], default)).Status);
            await server.Settings.SetPrimaryRouteModeAsync(RouteMode.Direct);
            await SaveHostAsync(server, ReplacementHost, 'b');
            server.RunningServices!.GetRequiredService<IOptions<OpenCodeAdapterOptions>>().Value.UpstreamBaseUrl =
                "https://provider.invalid/next/";
        }
        finally { gate.Resume.TrySetResult(); }
        using var rejected = await chat;
        Assert.Equal(HttpStatusCode.BadGateway, rejected.StatusCode);
        var safe = await rejected.Content.ReadAsStringAsync();
        Assert.Contains("host_authentication_error", safe);
        Assert.Equal(RouteMode.AdapterHost, Assert.Single(server.Metrics!.GetRecentRequests()).Route);
        Assert.DoesNotContain("private-host-message", safe);
        Assert.Equal(0, local.Calls);
        using var direct = await _client.GetAsync(endpoint + "/models");
        Assert.Equal(HttpStatusCode.OK, direct.StatusCode);
        await server.Settings.SetPrimaryRouteModeAsync(RouteMode.AdapterHost);
        using var remote = await _client.GetAsync(endpoint + "/models");
        Assert.Equal(HttpStatusCode.BadGateway, remote.StatusCode);
        Assert.Contains("host_authentication_error", await remote.Content.ReadAsStringAsync());
        Assert.Equal(2, host.Calls);
        Assert.Equal(1, local.Calls);
        Assert.Single(server.Metrics!.GetRecentRequests());
    }
}
