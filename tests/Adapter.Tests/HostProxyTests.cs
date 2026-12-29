using System.Net;
using OpenCodeGoAdapter.Credentials;

namespace Adapter.Tests;

public sealed class HostProxyTests : TestApp
{
    private const string Marker = "synthetic-gateway-details";
    private const string ProviderBody = """{"error":{"message":"synthetic-provider-response"}}""";
    private const string Target = "https://provider.invalid/base/v1/chat/completions";
    private readonly AdapterProfile _profile = new(new ProfileSettings
    {
        Url = "http://127.0.0.1:5150/go/v1", UpstreamBaseUrl = "https://provider.invalid/base/v1/",
        RouteMode = RouteMode.AdapterHost, LocalKeyEnv = "LOCAL", KeyEnvs = ["A", "B"]
    }, "local", [new ProviderKey("synthetic-one"), new ProviderKey("synthetic-two")]);

    private sealed class Gateway(Func<int, HttpResponseMessage> respond) : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls { get; private set; }
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(HostConnectionService.HttpClientName, name);
            return new HttpClient(this, false) { Timeout = Timeout.InfiniteTimeSpan };
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("https://host.invalid/host/v1/chat/completions", request.RequestUri!.AbsoluteUri);
            Assert.Equal(Target, Assert.Single(request.Headers.GetValues(HostProtocol.TargetHeader)));
            return Task.FromResult(respond(++Calls));
        }
    }

    private static HttpResponseMessage Reply(string? source, int status)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent(source == "provider" ? ProviderBody : Marker, Encoding.UTF8, "application/json")
        };
        if (source != null) response.Headers.Add(HostProtocol.SourceHeader, source);
        response.Headers.Add("X-Adapter-Debug", Marker);
        response.Headers.Add("X-Gateway-Debug", Marker);
        response.Headers.Add("x-ratelimit-remaining-requests", "0");
        response.Headers.Add("x-ratelimit-reset-requests", "1m");
        response.Headers.RetryAfter = new(TimeSpan.FromSeconds(45));
        return response;
    }

    private async Task<(int Status, string Body, IHeaderDictionary Headers)> Chat(Gateway gateway,
        AdapterProfile? profile, CancellationToken aborted = default)
    {
        ProviderAddress = new Uri("https://provider.invalid/base/v1/");
        using var body = new MemoryStream("{}"u8.ToArray());
        using var output = new MemoryStream();
        var context = new DefaultHttpContext { RequestAborted = aborted };
        context.Request.Method = "POST";
        context.Request.Body = body;
        context.Response.Body = output;
        if (profile != null) context.Features.Set(profile);
        var proxy = Get<OpenCodeProxyService>();
        var route = proxy.CaptureRoute(context, HostOperation.Chat, RouteMode.AdapterHost);
        var transport = new AdapterHostTransport(gateway, HostConnection.Create("https://host.invalid", new string('a', 64)));
        await proxy.ForwardAsync(context, route with { Transport = transport }, Session(Guid.NewGuid().ToString("D")));
        return (context.Response.StatusCode, Encoding.UTF8.GetString(output.ToArray()), context.Response.Headers);
    }

    private sealed class CancelDuringRead(CancellationTokenSource ide) : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ide.Cancel();
            return ValueTask.FromCanceled<int>(ide.Token);
        }
    }

    [Theory]
    [InlineData(200, 0)]
    [InlineData(401, 1)]
    public async Task IdeCancellationOnlyCountsConfirmedProviderErrors(int status, int errors)
    {
        using var ide = new CancellationTokenSource();
        using var gateway = new Gateway(_ =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new StreamContent(new CancelDuringRead(ide))
            };
            response.Content.Headers.ContentType = new("text/event-stream");
            response.Headers.Add(HostProtocol.SourceHeader, "provider");
            return response;
        });
        await Chat(gateway, _profile, ide.Token);
        var snapshot = Assert.Single(Metrics.GetRecentRequests());
        Assert.Equal(RequestOutcome.Cancelled, snapshot.Outcome);
        Assert.Equal(RouteMode.AdapterHost, snapshot.Route);
        Assert.Equal(status, snapshot.StatusCode);
        Assert.Equal(1, gateway.Calls);
        var usage = _profile.Keys[0].Usage();
        Assert.Equal(1, usage.Attempts);
        Assert.Equal(errors, usage.Errors);
        Assert.Equal(0, usage.Active);
        Assert.Equal(0, _profile.Keys[1].Usage().Attempts);
    }

    [Theory]
    [InlineData("host", 400, 502, "host_protocol_error")]
    [InlineData("host", 401, 502, "host_authentication_error")]
    [InlineData("host", 403, 502, "host_permission_error")]
    [InlineData("host", 429, 429, "host_rate_limit")]
    [InlineData("host", 503, 502, "host_error")]
    [InlineData("host", 504, 504, "timeout_error")]
    [InlineData(null, 429, 502, "upstream_error")]
    [InlineData("unknown", 401, 502, "upstream_error")]
    [InlineData("host, provider", 429, 502, "upstream_error")]
    [InlineData("provider", 307, 502, "upstream_error")]
    public async Task GatewayErrorsNeverLeakOrPenalizeProviderKeys(string? source, int code, int expected, string error)
    {
        using var gateway = new Gateway(_ => Reply(source, code));
        foreach (var profile in new AdapterProfile?[] { null, _profile })
        {
            var result = await Chat(gateway, profile);
            Assert.Equal(expected, result.Status);
            Assert.Contains(error, result.Body);
            Assert.DoesNotContain(Marker, result.Body);
            Assert.DoesNotContain(ProviderBody, result.Body);
            Assert.DoesNotContain(result.Headers, h => HostProtocol.IsReserved(h.Key) ||
                h.Key.StartsWith("x-", StringComparison.OrdinalIgnoreCase));
            Assert.False(result.Headers.ContainsKey("Retry-After"));
        }
        Assert.Equal(2, gateway.Calls);
        Assert.Equal(1, _profile.Keys[0].Usage().Attempts);
        Assert.Equal(0, _profile.Keys[1].Usage().Attempts);
        Assert.All(_profile.Keys, key =>
        {
            var usage = key.Usage();
            Assert.Equal(0, usage.Active);
            Assert.Equal(0, usage.Errors);
            Assert.Equal(0, usage.RateLimited);
            Assert.Equal(default, usage.AvailableAt);
            Assert.Null(usage.Quota);
        });
        Assert.Equal(0, Metrics.ActiveRequestCount);
        Assert.Equal(2, Metrics.HistoryCount);
        Assert.All(Metrics.GetRecentRequests(), item =>
        {
            Assert.Equal(expected, item.StatusCode);
            Assert.Equal(expected == 504, item.IsTimedOut);
        });
        Assert.DoesNotContain(Marker, JsonSerializer.Serialize(Get<LogBuffer>().GetSnapshot()));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(429)]
    [InlineData(504)]
    public async Task ProviderFailuresRetainStatusBytesAndAllowedHeaders(int status)
    {
        var pinned = new AdapterProfile(_profile.Settings with { Selection = KeyMode.Pinned, SelectedKey = "B" },
            _profile.LocalKey, _profile.Keys);
        using var gateway = new Gateway(_ => Reply("provider", status));
        foreach (var profile in new AdapterProfile?[] { null, pinned })
        {
            var result = await Chat(gateway, profile);
            Assert.Equal(status, result.Status);
            Assert.Equal(ProviderBody, result.Body);
            Assert.Equal("0", result.Headers["x-ratelimit-remaining-requests"].ToString());
            Assert.True(result.Headers.ContainsKey("Retry-After"));
            Assert.DoesNotContain(result.Headers, h => HostProtocol.IsReserved(h.Key) || h.Key == "X-Gateway-Debug");
        }
        Assert.Equal(2, gateway.Calls);
        Assert.Equal(0, pinned.Keys[0].Usage().Attempts);
        var usage = pinned.Keys[1].Usage();
        Assert.Equal(1, usage.Attempts);
        Assert.Equal(1, usage.Errors);
        Assert.Equal(0, usage.Active);
        Assert.Equal(status == 429 ? 1 : 0, usage.RateLimited);
        Assert.NotNull(usage.Quota);
        Assert.Equal(2, Metrics.HistoryCount);
        Assert.All(Metrics.GetRecentRequests(), item => Assert.Equal(RequestOutcome.HttpError, item.Outcome));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostFailureAfterProviderLimitReleasesBothSlotsOnce(bool disconnect)
    {
        using var gateway = new Gateway(call => call == 1 ? Reply("provider", 429)
            : disconnect ? throw new HttpRequestException(Marker) : Reply("host", 429));
        var result = await Chat(gateway, _profile);
        Assert.Equal(disconnect ? 502 : 429, result.Status);
        Assert.DoesNotContain(Marker, result.Body);
        Assert.DoesNotContain(ProviderBody, result.Body);
        Assert.Equal(2, gateway.Calls);
        var first = _profile.Keys[0].Usage();
        var second = _profile.Keys[1].Usage();
        Assert.Equal(1, first.RateLimited);
        Assert.Equal(1, first.Errors);
        Assert.Equal(0, second.RateLimited);
        Assert.Equal(0, second.Errors);
        Assert.Null(second.Quota);
        Assert.All(_profile.Keys, key =>
        {
            Assert.Equal(1, key.Usage().Attempts);
            Assert.Equal(0, key.Usage().Active);
        });
        Assert.Single(Metrics.GetRecentRequests());
        Assert.Equal(0, Metrics.ActiveRequestCount);
    }
}
