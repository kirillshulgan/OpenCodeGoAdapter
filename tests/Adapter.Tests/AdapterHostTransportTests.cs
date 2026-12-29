using System.IO.Pipelines;
using System.Net;
using System.Security.Cryptography;
using OpenCodeGoAdapter.Credentials;

namespace Adapter.Tests;

public sealed class AdapterHostTransportTests
{
    private const string Origin = "https://adapter.invalid:8443";
    private const string Base = "https://provider.invalid:9443/Case/go/v1/";
    private const string Key = "synthetic-provider";
    private readonly string _device = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private HostConnection Connection => HostConnection.Create(Origin, _device);

    private sealed class Clients(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler, IHttpClientFactory
    {
        public int HostClients { get; private set; }
        public int DirectClients { get; private set; }
        public int Calls { get; private set; }

        public HttpClient CreateClient(string name)
        {
            if (name == DirectTransport.HttpClientName) DirectClients++;
            Assert.Equal(HostConnectionService.HttpClientName, name);
            HostClients++;
            return new HttpClient(this, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            return send(request, token);
        }
    }

    private static UpstreamRequest Input(HostOperation operation = HostOperation.Models, Stream? body = null,
        string? session = null, string? accept = null, RouteMode route = RouteMode.AdapterHost,
        string? target = null, long? length = null) => new()
    {
        RouteMode = route, Operation = operation, Body = body, SessionId = session, Accept = accept,
        Target = target == null ? UpstreamTarget.Build(operation, new Uri(Base)) : new Uri(target),
        ContentLength = length
    };

    private static HttpResponseMessage Reply(string? source = "provider", int status = 200, HttpContent? content = null)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status) { Content = content };
        if (source != null) response.Headers.Add(HostProtocol.SourceHeader, source);
        return response;
    }

    private void VerifyHeaders(HttpRequestMessage message, string key, string target)
    {
        Assert.Equal(HttpVersion.Version11, message.Version);
        Assert.Equal(HttpVersionPolicy.RequestVersionExact, message.VersionPolicy);
        Assert.True(message.Headers.Authorization is { Scheme: "Bearer" } auth && auth.Parameter == _device);
        Assert.True(message.Headers.GetValues(HostProtocol.KeyHeader).SequenceEqual([key]));
        Assert.Equal(target, Assert.Single(message.Headers.GetValues(HostProtocol.TargetHeader)));
        Assert.All(message.Headers, field => Assert.True(field.Key is "Authorization" or "Accept"
            or "x-opencode-session" or HostProtocol.TargetHeader or HostProtocol.KeyHeader));
    }

    [Theory]
    [InlineData(HostOperation.Models, "/host/v1/models", Base + "models")]
    [InlineData(HostOperation.GoUsage, "/host/v1/usage", HostProtocol.GoUsageUrl)]
    public async Task GetUsesOnlyDeviceAuthorizationAndExactTarget(HostOperation operation, string path, string target)
    {
        using var clients = new Clients((message, _) =>
        {
            Assert.Equal(HttpMethod.Get, message.Method);
            Assert.Equal(Origin + path, message.RequestUri!.AbsoluteUri);
            Assert.Null(message.Content);
            Assert.False(message.Headers.Contains("x-opencode-session"));
            VerifyHeaders(message, Key, target);
            Assert.Equal("application/json, */*", message.Headers.Accept.ToString());
            var reply = Reply(content: new StringContent("{}", Encoding.UTF8, "application/json"));
            reply.RequestMessage = message;
            reply.Headers.Add("X-Adapter-Other", "discard");
            reply.Headers.Add("x-ratelimit-remaining-requests", "3");
            return Task.FromResult(reply);
        });
        var transport = new AdapterHostTransport(clients, Connection);
        var result = await transport.SendOnceAsync(Input(operation, accept:
            "text/event-stream, APPLICATION/JSON, text/html, */*"), Key, default);
        using var response = result.Response;
        Assert.Equal(ResponseSource.Provider, result.Source);
        Assert.Null(response.RequestMessage);
        Assert.DoesNotContain(response.Headers, pair => HostProtocol.IsReserved(pair.Key));
        Assert.Equal("3", Assert.Single(response.Headers.GetValues("x-ratelimit-remaining-requests")));
        Assert.Equal("{}", await response.Content.ReadAsStringAsync());
        Assert.Equal(1, clients.Calls);
        Assert.Equal(0, clients.DirectClients);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyTheCallerCanReplayChatAndChangeItsKey(bool sessionEnabled)
    {
        var bytes = Encoding.UTF8.GetBytes(" { \"stream\":true, \"text\":\"Привет\" }\r\n");
        using var body = new MemoryStream(bytes);
        body.Position = body.Length;
        var session = sessionEnabled ? Guid.NewGuid().ToString("D") : null;
        var input = Input(HostOperation.Chat, body, session, "text/event-stream, application/json",
            length: sessionEnabled ? bytes.Length : null);
        HttpRequestMessage? first = null;
        using var clients = new Clients(async (message, token) =>
        {
            Assert.Equal(HttpMethod.Post, message.Method);
            Assert.Equal(Origin + "/host/v1/chat/completions", message.RequestUri!.AbsoluteUri);
            VerifyHeaders(message, first == null ? Key : "another-provider", Base + "chat/completions");
            Assert.Equal("text/event-stream, application/json", message.Headers.Accept.ToString());
            if (sessionEnabled) Assert.Equal(session, Assert.Single(message.Headers.GetValues("x-opencode-session")));
            else Assert.False(message.Headers.Contains("x-opencode-session"));
            Assert.Equal("application/json; charset=utf-8", message.Content!.Headers.ContentType!.ToString());
            Assert.Equal(input.ContentLength, message.Content.Headers.ContentLength);
            using var sent = new MemoryStream();
            await message.Content.CopyToAsync(sent, token);
            Assert.Equal(bytes, sent.ToArray());
            if (first == null)
            {
                first = message;
                return Reply(status: 429);
            }
            Assert.NotSame(first, message);
            Assert.NotSame(first.Content, message.Content);
            return Reply();
        });
        var transport = new AdapterHostTransport(clients, Connection);
        var limited = await transport.SendOnceAsync(input, Key, default);
        using (limited.Response) Assert.Equal(HttpStatusCode.TooManyRequests, limited.Response.StatusCode);
        Assert.Equal(ResponseSource.Provider, limited.Source);
        Assert.Equal(1, clients.Calls);
        Assert.True(body.CanRead);
        var next = await transport.SendOnceAsync(input, "another-provider", default);
        using (next.Response) Assert.Equal(HttpStatusCode.OK, next.Response.StatusCode);
        Assert.Equal(2, clients.Calls);
        Assert.Equal(0, clients.DirectClients);
        Assert.True(body.CanRead);
    }

    [Fact]
    public async Task HeadersAndFirstSseBytesAreAvailableBeforeEndOfStream()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var pipe = new Pipe();
        using var content = new StreamContent(pipe.Reader.AsStream());
        content.Headers.ContentType = new("text/event-stream");
        using var clients = new Clients((_, _) => Task.FromResult(Reply(content: content)));
        using var body = new MemoryStream("{}"u8.ToArray());
        var transport = new AdapterHostTransport(clients, Connection);
        var attempt = await transport.SendOnceAsync(Input(HostOperation.Chat, body), Key, timeout.Token)
            .WaitAsync(timeout.Token);
        using var response = attempt.Response;
        Assert.Same(content, response.Content);
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        var fragment = "data: {\"delta\":\""u8.ToArray();
        await pipe.Writer.WriteAsync(fragment, timeout.Token);
        var actual = new byte[fragment.Length];
        await stream.ReadExactlyAsync(actual, timeout.Token);
        Assert.Equal(fragment, actual);
        await pipe.Writer.CompleteAsync();
        Assert.Equal(0, await stream.ReadAsync(actual, timeout.Token));
        Assert.Equal(1, clients.Calls);
    }

    [Theory]
    [InlineData("host", 401, ResponseSource.Host)]
    [InlineData("host", 429, ResponseSource.Host)]
    [InlineData("host", 504, ResponseSource.Host)]
    [InlineData("provider", 401, ResponseSource.Provider)]
    [InlineData("provider", 429, ResponseSource.Provider)]
    public async Task ErrorOriginIsPreservedWithoutRetries(string source, int status, ResponseSource expected)
    {
        var stream = new MemoryStream();
        using var clients = new Clients((_, _) => Task.FromResult(Reply(source, status, new StreamContent(stream))));
        var result = await new AdapterHostTransport(clients, Connection).SendOnceAsync(Input(), Key, default);
        using (result.Response)
        {
            Assert.Equal(expected, result.Source);
            Assert.Equal(status, (int)result.Response.StatusCode);
            Assert.True(stream.CanRead);
        }
        Assert.False(stream.CanRead);
        Assert.Equal(1, clients.Calls);
        Assert.Equal(0, clients.DirectClients);
    }

    [Theory]
    [InlineData(null, 200, false, false)]
    [InlineData("unknown", 429, false, false)]
    [InlineData("provider", 429, true, false)]
    [InlineData("provider, host", 200, false, false)]
    [InlineData("host", 200, false, false)]
    [InlineData("provider", 307, false, false)]
    [InlineData("provider", 200, false, true)]
    public async Task InvalidRepliesAreDisposedWithoutReadingOrFollowing(string? source, int status, bool duplicate,
        bool encoded)
    {
        var stream = new MemoryStream();
        using var clients = new Clients((_, _) =>
        {
            var response = Reply(source, status, new StreamContent(stream));
            if (duplicate) response.Headers.Add(HostProtocol.SourceHeader, source);
            if (encoded) response.Content.Headers.ContentEncoding.Add("gzip");
            response.Headers.Location = new Uri("https://other.invalid/");
            return Task.FromResult(response);
        });
        var transport = new AdapterHostTransport(clients, Connection);
        await Assert.ThrowsAsync<HttpRequestException>(() => transport.SendOnceAsync(Input(), Key, default));
        Assert.False(stream.CanRead);
        Assert.Equal(1, clients.Calls);
        Assert.Equal(0, clients.DirectClients);
    }

    [Fact]
    public async Task BadRoutesTargetsSessionsAndCredentialsFailBeforeCreatingAClient()
    {
        using var clients = new Clients((_, _) => throw new InvalidOperationException());
        var transport = new AdapterHostTransport(clients, Connection);
        using var body = new MemoryStream("{}"u8.ToArray());
        foreach (var request in new[]
        {
            Input(route: RouteMode.Direct), Input(route: RouteMode.Invalid),
            Input(target: "http://provider.invalid/v1/models"), Input(target: Base + "models?override"),
            Input(target: Base + "chat/completions"), Input(HostOperation.GoUsage, target: Base + "usage"),
            Input(body: body), Input(session: Guid.NewGuid().ToString("D")),
            Input(HostOperation.Chat), Input(HostOperation.Chat, body, "untrusted-id")
        })
            await Assert.ThrowsAsync<InvalidOperationException>(() => transport.SendOnceAsync(request, Key, default));
        foreach (var key in new[] { "", "bad key", "one,two", _device })
            await Assert.ThrowsAsync<InvalidOperationException>(() => transport.SendOnceAsync(Input(), key, default));
        Assert.Equal(0, clients.HostClients);
        Assert.Equal(0, clients.DirectClients);
    }

    [Fact]
    public async Task CancellationAtHeadersClosesTheResponseButNotTheChatInput()
    {
        using var stop = new CancellationTokenSource();
        using var body = new MemoryStream("{}"u8.ToArray());
        var stream = new MemoryStream();
        using var clients = new Clients((_, _) =>
        {
            var response = Reply(content: new StreamContent(stream));
            stop.Cancel();
            return Task.FromResult(response);
        });
        var transport = new AdapterHostTransport(clients, Connection);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            transport.SendOnceAsync(Input(HostOperation.Chat, body), Key, stop.Token));
        Assert.False(stream.CanRead);
        Assert.True(body.CanRead);
        Assert.Equal(1, clients.Calls);
    }

    [Fact]
    public async Task CancellationAndNetworkFailureCannotReplayOrFallBack()
    {
        using var stop = new CancellationTokenSource();
        using var clients = new Clients((_, token) =>
        {
            stop.Cancel();
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException();
        });
        var transport = new AdapterHostTransport(clients, Connection);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transport.SendOnceAsync(Input(), Key, stop.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transport.SendOnceAsync(Input(), Key, stop.Token));
        Assert.Equal(1, clients.HostClients);
        Assert.Equal(1, clients.Calls);
        Assert.Equal(0, clients.DirectClients);
        using var offline = new Clients((_, _) => throw new HttpRequestException());
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            new AdapterHostTransport(offline, Connection).SendOnceAsync(Input(), Key, default));
        Assert.Equal(1, offline.Calls);
        Assert.Equal(0, offline.DirectClients);
    }
}
