using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using System.Net;

namespace Adapter.Tests;

public sealed class TransportTests : TestApp
{
    [Fact]
    public async Task ReservedHeadersCannotAcquireProfileKeysOnEitherRoute()
    {
        await using var provider = LocalBuilder(App.Environment.ContentRootPath).Build();
        var calls = 0;
        provider.Run(_ => { Interlocked.Increment(ref calls); return Task.CompletedTask; });
        await provider.StartAsync();
        var options = Get<IOptions<OpenCodeAdapterOptions>>().Value;
        AdapterProfile Profile(string origin, RouteMode route) => new(new ProfileSettings
        {
            Url = $"{origin}/{route}/v1", RouteMode = route,
            UpstreamBaseUrl = provider.Urls.Single() + "/base/v1/",
            LocalKeyEnv = "LOCAL", KeyEnvs = ["KEY"]
        }, "local", [new ProviderKey("synthetic-provider")]);
        options.UseProfiles([Profile("http://127.0.0.1", RouteMode.Direct)]);
        App.UseProfileRoutes();
        App.UseRouting();
        App.UseMiddleware<AuthenticationMiddleware>();
        App.MapProxyEndpoints();
        await App.StartAsync();
        var origin = App.Urls.Single();
        options.UseProfiles([Profile(origin, RouteMode.Direct), Profile(origin, RouteMode.AdapterHost)]);
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        client.DefaultRequestHeaders.Authorization = new("Bearer", "local");
        foreach (var profile in options.Profiles)
        {
            foreach (var suffix in new[] { "models", "chat/completions", "keys/usage" })
            {
                var chat = suffix == "chat/completions";
                using var request = new HttpRequestMessage(chat ? HttpMethod.Post : HttpMethod.Get,
                    profile.Settings.Url + "/" + suffix);
                if (chat) request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                request.Headers.Add("x-ADAPTER-target-url", "https://other.invalid/v1/models");
                using var response = await client.SendAsync(request);
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            }
            using var usage = await client.GetAsync(profile.Settings.Url + "/keys/usage");
            Assert.Equal(HttpStatusCode.OK, usage.StatusCode);
            Assert.Equal(0, Assert.Single(profile.Keys).Usage().Attempts);
        }
        Assert.Equal(0, calls);
        Assert.Empty(Metrics.GetRecentRequests());
    }

    [Theory]
    [InlineData(RouteMode.Direct, "")]
    [InlineData(RouteMode.Direct, "bad key")]
    [InlineData(RouteMode.AdapterHost, "provider")]
    [InlineData(RouteMode.Invalid, "provider")]
    public async Task DirectRejectsBadKeyOrRouteBeforeCreatingAClient(RouteMode route, string key)
    {
        var request = new UpstreamRequest
        {
            RouteMode = route, Operation = HostOperation.Models, Target = new Uri("https://mock.invalid/v1/models")
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new DirectTransport(new RejectClient()).SendOnceAsync(request, key, default));
    }

    private sealed class RejectClient : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new Xunit.Sdk.XunitException("Unexpected client.");
    }

    [Fact]
    public void OnlyDirectCanResolveWithoutAHostConnectionForAnyOperation()
    {
        var direct = new DirectTransport(new RejectClient());
        foreach (var operation in Enum.GetValues<HostOperation>())
        {
            var target = UpstreamTarget.Build(operation, new Uri("https://provider.invalid/api/v1/"));
            Assert.Same(direct, UpstreamRouting.Select(RouteMode.Direct, operation, target, direct, null));
            foreach (var mode in new[] { RouteMode.AdapterHost, RouteMode.Invalid, (RouteMode)999 })
                Assert.Null(UpstreamRouting.Select(mode, operation, target, direct, App.Services));
        }
    }

    [Theory]
    [InlineData(RouteMode.Direct)]
    [InlineData(RouteMode.AdapterHost)]
    public async Task EmptyProfileCannotBorrowAnAvailablePrimaryKey(RouteMode route)
    {
        var (context, profile) = CreateChat();
        context.Features.Set(new AdapterProfile(profile.Settings with { RouteMode = route }, profile.LocalKey, []));
        var transport = new ScriptedTransport(ResponseSource.Provider);
        await Proxy(transport).ForwardAsync(context, HostOperation.Chat, Session("empty"), RouteMode.Direct);
        Assert.Equal(503, context.Response.StatusCode);
        Assert.Empty(transport.Calls);
        Assert.Equal(0, Metrics.ActiveRequestCount);
    }

    [Fact]
    public async Task DirectSendsOnceAndIgnoresAnUntrustedSourceHeader()
    {
        await using var provider = LocalBuilder(App.Environment.ContentRootPath).Build();
        var calls = 0;
        provider.Run(async context =>
        {
            Interlocked.Increment(ref calls);
            var input = context.Request;
            using var reader = new StreamReader(input.Body);
            var valid = input.Method == "POST" && input.Path == "/prefix/v1/chat/completions" &&
                input.Headers.Authorization == "Bearer synthetic" && input.Headers.Accept == "text/event-stream" &&
                input.Headers["x-opencode-session"] == "session" &&
                !input.Headers.Keys.Any(HostProtocol.IsReserved) && await reader.ReadToEndAsync() == "{}";
            context.Response.Headers[HostProtocol.SourceHeader] = "host";
            context.Response.StatusCode = valid ? 429 : 400;
            await context.Response.WriteAsync("limited");
        });
        await provider.StartAsync();
        var transport = Get<IUpstreamTransport>();
        using var body = new MemoryStream("{}"u8.ToArray());
        body.Position = body.Length;
        var input = new UpstreamRequest
        {
            RouteMode = RouteMode.Direct,
            Operation = HostOperation.Chat,
            Target = new Uri(provider.Urls.Single() + "/prefix/v1/chat/completions"),
            Body = body, SessionId = "session", Accept = "text/event-stream"
        };

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var result = await transport.SendOnceAsync(input, "synthetic", timeout.Token);
        using var response = result.Response;
        Assert.Equal(ResponseSource.Provider, result.Source);
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal("limited", await response.Content.ReadAsStringAsync(timeout.Token));
        Assert.True(body.CanRead);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(ResponseSource.Provider, true)]
    [InlineData(ResponseSource.Host, false)]
    [InlineData(ResponseSource.Unknown, false)]
    public async Task OnlyConfirmedProviderLimitChangesQuotaAndSelectsAnotherKey(
        ResponseSource firstSource, bool retry)
    {
        var transport = new ScriptedTransport(firstSource);
        var (context, profile) = CreateChat();
        await Proxy(transport).ForwardAsync(context, HostOperation.Chat, Session("stable"), RouteMode.AdapterHost);

        Assert.Equal(firstSource switch
        {
            ResponseSource.Provider => 200,
            ResponseSource.Host => 429,
            _ => 502
        }, context.Response.StatusCode);
        Assert.Equal(retry ? 2 : 1, transport.Calls.Count);
        Assert.Equal("one", transport.Calls[0].Key);
        Assert.Equal("stable", transport.Calls[0].Request.SessionId);
        Assert.Equal("https://provider.invalid/base/v1/chat/completions",
            transport.Calls[0].Request.Target.AbsoluteUri);
        if (retry)
        {
            Assert.Equal("two", transport.Calls[1].Key);
            Assert.Same(transport.Calls[0].Request, transport.Calls[1].Request);
            Assert.Equal(transport.Calls[0].Token, transport.Calls[1].Token);
        }
        var first = profile.Keys[0].Usage();
        Assert.Equal(retry ? 1 : 0, first.Errors);
        Assert.Equal(retry ? 1 : 0, first.RateLimited);
        Assert.Equal(retry, first.AvailableAt > DateTimeOffset.UtcNow);
        Assert.Equal(retry, first.Quota is not null);
        Assert.Equal(retry ? 1 : 0, profile.Keys[1].Usage().Attempts);
        Assert.All(profile.Keys, key => Assert.Equal(0, key.Usage().Active));
        Assert.Single(Metrics.GetRecentRequests());
        Assert.Equal(0, Metrics.ActiveRequestCount);
    }

    [Fact]
    public async Task InvalidProfileRouteNeverUsesThePrimaryOrAcquiresAKey()
    {
        var (context, profile) = CreateChat();
        var invalid = new AdapterProfile(profile.Settings with { RouteMode = RouteMode.Invalid },
            profile.LocalKey, profile.Keys);
        context.Features.Set(invalid);
        var transport = new ScriptedTransport(ResponseSource.Provider);
        await Proxy(transport).ForwardAsync(context, HostOperation.Chat, Session("stable"), RouteMode.Direct);
        Assert.Equal(503, context.Response.StatusCode);
        Assert.Empty(transport.Calls);
        Assert.All(invalid.Keys, key => Assert.Equal(0, key.Usage().Attempts));
        Assert.Equal(0, Metrics.ActiveRequestCount);
        Assert.Equal(RequestOutcome.HttpError, Assert.Single(Metrics.GetRecentRequests()).Outcome);
    }

    [Fact]
    public async Task CancellationBetweenAttemptsDoesNotAcquireAnotherKey()
    {
        using var cancellation = new CancellationTokenSource();
        var transport = new ScriptedTransport(ResponseSource.Provider, cancellation.Cancel);
        var (context, profile) = CreateChat();
        context.RequestAborted = cancellation.Token;
        await Proxy(transport).ForwardAsync(context, HostOperation.Chat, Session("stable"), RouteMode.Direct);
        Assert.Single(transport.Calls);
        Assert.Equal(0, profile.Keys[1].Usage().Attempts);
        Assert.All(profile.Keys, key => Assert.Equal(0, key.Usage().Active));
        Assert.Equal(RequestOutcome.Cancelled, Assert.Single(Metrics.GetRecentRequests()).Outcome);
    }

    private OpenCodeProxyService Proxy(IUpstreamTransport transport) =>
        new(transport, Get<IOptions<OpenCodeAdapterOptions>>(), Get<AdapterLogger>(), Metrics,
            Get<IHostApplicationLifetime>());

    private static (DefaultHttpContext, AdapterProfile) CreateChat()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Body = new MemoryStream("{}"u8.ToArray());
        context.Request.Headers[HostProtocol.TargetHeader] = "https://ignored.invalid/";
        var profile = new AdapterProfile(new ProfileSettings
        {
            Url = "http://127.0.0.1:5150/test/v1", UpstreamBaseUrl = "https://provider.invalid/base/v1/",
            LocalKeyEnv = "LOCAL", KeyEnvs = ["A", "B"]
        }, "local", [new ProviderKey("one"), new ProviderKey("two")]);
        context.Features.Set(profile);
        return (context, profile);
    }

    private sealed class ScriptedTransport(ResponseSource firstSource, Action? onLimit = null) : IUpstreamTransport
    {
        public List<(UpstreamRequest Request, string Key, CancellationToken Token)> Calls { get; } = [];

        public Task<AttemptResponse> SendOnceAsync(UpstreamRequest request, string providerKey, CancellationToken token)
        {
            Calls.Add((request, providerKey, token));
            var first = Calls.Count == 1;
            var response = new HttpResponseMessage(first ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
            if (first)
            {
                response.Headers.Add("x-ratelimit-remaining-requests", "0");
                response.Headers.Add("x-ratelimit-reset-requests", "1m");
                onLimit?.Invoke();
            }
            return Task.FromResult(new AttemptResponse(response, first ? firstSource : ResponseSource.Provider));
        }
    }
}
