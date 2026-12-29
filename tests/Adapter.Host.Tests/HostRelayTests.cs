using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using OpenCodeGoAdapter;
using OpenCodeGoAdapter.Host;
using OpenCodeGoAdapter.Proxy;

namespace Adapter.Host.Tests;

public sealed partial class HostTests
{
    private const string WorkModels = "/host/v1/models";
    private const string ProviderName = "provider.invalid";

    [Fact]
    public async Task MixedDnsAnswerFailsOnceBeforeOpeningTheSocket()
    {
        var token = Token();
        var settings = RelaySettings(token);
        var lookups = 0;
        await using var host = HostApplication.Build(settings, null, () =>
            ProviderConnection.CreateHandler((name, ct) =>
            {
                if (name != ProviderName) throw new InvalidOperationException();
                Interlocked.Increment(ref lookups);
                return Task.FromResult(new[] { IPAddress.Loopback, IPAddress.Parse("93.184.216.34") });
            }));
        await host.StartAsync();
        using var client = Client(settings);
        await Expect(client, Request("POST", CheckModels, token, Models), 204);
        Assert.Equal(0, lookups);
        await Expect(client, Request("GET", WorkModels, token, Models, Token()), 502);
        Assert.Equal(1, lookups);
        await host.StopAsync();
    }

    [Fact]
    public async Task ExcessiveDeclaredLengthIsRejectedBeforeReadingOrForwarding()
    {
        var token = Token();
        var settings = RelaySettings(token);
        var calls = 0;
        await using var host = HostApplication.Build(settings, (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        });
        await host.StartAsync();
        using var client = Client(settings);
        using var request = Request("POST", WorkChat, token, Chat, Token(), "{}");
        request.Content!.Headers.ContentLength = HostEndpoints.MaxBodyBytes + 1;
        request.Headers.ExpectContinue = true;
        await Expect(client, request, 413);
        Assert.Equal(0, calls);
        await host.StopAsync();
    }

    [Fact]
    public void ConnectionPolicyRequiresPublicNonLocalAddressesOnly()
    {
        var v4 = IPAddress.Parse("93.184.216.34");
        var v6 = IPAddress.Parse("2606:4700:4700::1111");
        ProviderConnection.ValidateAddresses([v4, v6], [IPAddress.Loopback]);
        Assert.Throws<HttpRequestException>(() => ProviderConnection.ValidateAddresses([], []));
        Assert.Throws<HttpRequestException>(() => ProviderConnection.ValidateAddresses([v4, v6], [v4]));
        foreach (var value in new[] { "0.1.2.3", "10.5.6.7", "100.64.0.1", "127.0.0.2", "169.254.169.254",
            "172.31.0.1", "192.168.1.4", "192.0.2.1", "198.18.0.1", "203.0.113.1", "224.0.0.1",
            "255.255.255.255", "168.63.129.16", "::", "::1", "::ffff:127.0.0.1", "::ffff:93.184.216.34",
            "fc00::1", "fe80::1", "ff02::1", "64:ff9b::7f00:1", "2001:db8::1", "2002:7f00:1::1" })
        {
            var address = IPAddress.Parse(value);
            Assert.False(ProviderConnection.IsPublic(address), value);
            Assert.Throws<HttpRequestException>(() => ProviderConnection.ValidateAddresses([v4, address], []));
        }
        using var handler = ProviderConnection.CreateHandler();
        Assert.False(handler.AllowAutoRedirect || handler.UseCookies || handler.UseProxy);
        Assert.Null(handler.SslOptions.RemoteCertificateValidationCallback);
        Assert.NotNull(handler.ConnectCallback);
        Assert.Equal(TimeSpan.Zero, handler.PooledConnectionLifetime);
    }

    // Isolated TLS origin: keep the requested hostname, trust only a temporary certificate,
    // and replace the TCP destination inside this test assembly only.
    private sealed class Origin : IAsyncDisposable
    {
        private readonly WebApplication _server;
        private readonly X509Certificate2 _certificate;
        private readonly int _port = FreePort();
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public Origin(RequestDelegate respond, string name = ProviderName)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var cert = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256);
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName(name);
            cert.CertificateExtensions.Add(names.Build());
            cert.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            // Windows Schannel needs a key handle that survives the TLS handshake.
            using var generated = cert.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
            _certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pkcs12), null);
            var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { Args = [] });
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrelCore().UseSockets().UseKestrelHttpsConfiguration();
            builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, _port, l => l.UseHttps(_certificate)));
            _server = builder.Build();
            _server.Run(ctx =>
            {
                Interlocked.Increment(ref _calls);
                return respond(ctx);
            });
        }

        public Task StartAsync() => _server.StartAsync();

        public HttpMessageHandler Handler()
        {
            var handler = ProviderConnection.CreateHandler();
            handler.SslOptions.CertificateChainPolicy = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust,
                CustomTrustStore = { _certificate },
                RevocationMode = X509RevocationMode.NoCheck,
                DisableCertificateDownloads = true
            };
            handler.ConnectCallback = async (context, ct) =>
            {
                Assert.Equal(ProviderName, context.DnsEndPoint.Host);
                Assert.Equal(443, context.DnsEndPoint.Port);
                return await ProviderConnection.OpenSocketAsync([IPAddress.Loopback], _port, ct);
            };
            return handler;
        }

        public async ValueTask DisposeAsync()
        {
            await _server.StopAsync();
            await _server.DisposeAsync();
            _certificate.Dispose();
        }
    }

    private static HostSettings RelaySettings(string token, int timeout = 20, int slots = 4) => new()
    {
        ListenUrl = Url(FreePort()), RequestTimeoutSeconds = timeout, MaxConcurrentRequests = slots,
        Devices = [Device(token, Rule("models", Models), Rule("chat", Chat), Rule("usage", HostProtocol.GoUsageUrl))]
    };

    private static void CheckSource(HttpResponseMessage response, int code, string source)
    {
        Assert.Equal(code, (int)response.StatusCode);
        Assert.Equal(source, Assert.Single(response.Headers.GetValues(HostProtocol.SourceHeader)));
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public async Task TestOriginUsesHttpsAndLocalTrustOnly()
    {
        await using var origin = new Origin(ctx => ctx.Response.WriteAsync(ctx.Request.Scheme));
        await origin.StartAsync();
        using var client = new HttpClient(origin.Handler()) { Timeout = TimeSpan.FromSeconds(5) };
        Assert.Equal("https", await client.GetStringAsync(Models));
    }

    [Fact]
    public async Task HttpsModelsAndChatPreserveBytesAndOnlyTheAllowedHeaders()
    {
        var token = Token();
        var modelKey = Token();
        var chatKey = Token();
        var session = Guid.NewGuid().ToString("D");
        const string body = """{ "messages" : [], "stream": false, "test":"строка" }""";
        var bytes = Encoding.UTF8.GetBytes(" { \"test\": \"ответ\" }\r\n");
        await using var origin = new Origin(async ctx =>
        {
            var r = ctx.Request;
            var chat = r.Method == "POST";
            Assert.Equal(ProviderName, r.Host.Host);
            Assert.Equal(chat ? "/api/v1/chat/completions" : "/api/v1/models", r.Path.Value);
            Assert.True(r.Headers.Authorization == "Bearer " + (chat ? chatKey : modelKey));
            Assert.Equal(AdapterVersion.UserAgent, r.Headers.UserAgent.ToString());
            Assert.DoesNotContain(r.Headers.Keys, HostProtocol.IsReserved);
            Assert.False(r.Headers.ContainsKey("Cookie") || r.Headers.ContainsKey("X-Forwarded-For"));
            if (chat)
            {
                Assert.Equal(session, r.Headers["x-opencode-session"].ToString());
                using var input = new MemoryStream();
                await r.Body.CopyToAsync(input, ctx.RequestAborted);
                Assert.Equal(Encoding.UTF8.GetBytes(body), input.ToArray());
            }
            ctx.Response.ContentType = "application/json; charset=utf-8";
            ctx.Response.ContentLength = bytes.Length;
            ctx.Response.Headers[HostProtocol.SourceHeader] = "host";
            ctx.Response.Headers[HostProtocol.KeyHeader] = "synthetic-marker";
            ctx.Response.Headers.SetCookie = "ignored=1";
            ctx.Response.Headers["X-RateLimit-Remaining-Tokens"] = "123";
            ctx.Response.Headers["X-Extra"] = "ignored";
            await ctx.Response.Body.WriteAsync(bytes, ctx.RequestAborted);
        });
        await origin.StartAsync();
        var settings = RelaySettings(token);
        await using var host = HostApplication.Build(settings, null, origin.Handler);
        await host.StartAsync();
        using var client = Client(settings);
        await Expect(client, Request("GET", WorkModels, Token(), Models, modelKey), 401);
        await Expect(client, Request("POST", CheckModels, token, Models), 204);
        Assert.Equal(0, origin.Calls);
        foreach (var chat in new[] { false, true })
        {
            using var request = chat ? Request("POST", WorkChat, token, Chat, chatKey, body)
                : Request("GET", WorkModels, token, Models, modelKey);
            request.Headers.Add("Cookie", "ignored=1");
            request.Headers.Add("X-Forwarded-For", "ignored");
            if (chat) request.Headers.Add("x-opencode-session", session);
            using var response = await client.SendAsync(request);
            CheckSource(response, 200, "provider");
            Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal("123", Assert.Single(response.Headers.GetValues("X-RateLimit-Remaining-Tokens")));
            foreach (var name in new[] { "Set-Cookie", "X-Extra", HostProtocol.KeyHeader })
                Assert.False(response.Headers.Contains(name));
            Assert.Equal(bytes, await response.Content.ReadAsByteArrayAsync());
        }
        Assert.Equal(2, origin.Calls);
        await host.StopAsync();
    }

    [Fact]
    public async Task SseFirstBytesArriveBeforeCompletionAndOccupiedSlotReturnsHost429()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bytes = Encoding.UTF8.GetBytes("data: {\"test\":\"тест\"}\n\ndata: [DONE]\n\n");
        var split = Array.IndexOf(bytes, (byte)0xd1) + 1;
        Assert.True(split > 1);
        await using var origin = new Origin(async ctx =>
        {
            Assert.Equal("text/event-stream", ctx.Request.Headers.Accept.ToString());
            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.Body.WriteAsync(bytes.AsMemory(0, split), ct);
            await ctx.Response.Body.FlushAsync(ct);
            await release.Task.WaitAsync(ct);
            await ctx.Response.Body.WriteAsync(bytes.AsMemory(split), ct);
        });
        await origin.StartAsync();
        var token = Token();
        var settings = RelaySettings(token, slots: 1);
        await using var host = HostApplication.Build(settings, null, origin.Handler);
        await host.StartAsync(ct);
        using var client = Client(settings);
        using var request = Request("POST", WorkChat, token, Chat, Token(), """{"stream":true}""");
        request.Headers.Add("Accept", "text/event-stream");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        CheckSource(response, 200, "provider");
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        var first = new byte[split];
        try
        {
            await input.ReadExactlyAsync(first, ct);
            Assert.Equal(bytes[..split], first);
            await Expect(client, Request("GET", WorkModels, token, Models, Token()), 429);
            await Expect(client, Request("POST", CheckModels, token, Models), 204);
            Assert.Equal(1, origin.Calls);
        }
        finally { release.TrySetResult(); }
        using var tail = new MemoryStream();
        await input.CopyToAsync(tail, ct);
        Assert.Equal(bytes[split..], tail.ToArray());
        await host.StopAsync(ct);
    }

    [Theory]
    [InlineData(429, 429)]
    [InlineData(401, 401)]
    [InlineData(503, 503)]
    [InlineData(307, 502)]
    public async Task ProviderErrorsAreNotRetriedAndRedirectsNeverLeaveHost(int status, int expected)
    {
        await using var origin = new Origin(async ctx =>
        {
            ctx.Response.StatusCode = status;
            ctx.Response.Headers[HostProtocol.SourceHeader] = "host";
            ctx.Response.Headers.RetryAfter = "11";
            ctx.Response.Headers.Location = "/unused";
            await ctx.Response.WriteAsync("synthetic-error");
        });
        await origin.StartAsync();
        var token = Token();
        var settings = RelaySettings(token);
        await using var host = HostApplication.Build(settings, null, origin.Handler);
        await host.StartAsync();
        using var client = Client(settings);
        using var request = Request("POST", WorkChat, token, Chat, Token(), "{}");
        using var response = await client.SendAsync(request);
        CheckSource(response, expected, status == 307 ? "host" : "provider");
        Assert.Null(response.Headers.Location);
        Assert.Equal(status == 307 ? "" : "synthetic-error", await response.Content.ReadAsStringAsync());
        Assert.Equal(status == 307 ? null : "11", response.Headers.RetryAfter?.ToString());
        Assert.Equal(1, origin.Calls);
        await host.StopAsync();
    }

    [Fact]
    public async Task CertificateForDifferentNameIsRejectedBeforeSendingCredentials()
    {
        await using var origin = new Origin(_ => Task.CompletedTask, "different.invalid");
        await origin.StartAsync();
        var token = Token();
        var settings = RelaySettings(token);
        await using var host = HostApplication.Build(settings, null, origin.Handler);
        await host.StartAsync();
        using var client = Client(settings);
        await Expect(client, Request("GET", WorkModels, token, Models, Token()), 502);
        Assert.Equal(0, origin.Calls);
        await host.StopAsync();
    }

    private sealed class UsageHandler(string key) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(HostProtocol.GoUsageUrl, request.RequestUri!.AbsoluteUri);
            Assert.True(request.Headers.Authorization?.Parameter == key);
            Assert.Null(request.Content);
            Assert.DoesNotContain(request.Headers, h => HostProtocol.IsReserved(h.Key));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("""{"usage":7}""", Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public async Task GoUsageUsesOnlyItsFixedEndpointAndTheProvidedKey()
    {
        var token = Token();
        var key = Token();
        var handler = new UsageHandler(key);
        var settings = RelaySettings(token);
        await using var host = HostApplication.Build(settings, null, () => handler);
        await host.StartAsync();
        using var client = Client(settings);
        await Expect(client, Request("GET", "/host/v1/usage", token, Models, key), 403);
        using var request = Request("GET", "/host/v1/usage", token, HostProtocol.GoUsageUrl, key);
        using var response = await client.SendAsync(request);
        CheckSource(response, 200, "provider");
        Assert.Equal("""{"usage":7}""", await response.Content.ReadAsStringAsync());
        Assert.Equal(1, handler.Calls);
        await host.StopAsync();
    }

    [Theory]
    [InlineData("close", 502)]
    [InlineData("timeout", 504)]
    [InlineData("encoding", 502)]
    public async Task FailureBeforeFirstByteClearsProviderMetadata(string reason, int status)
    {
        await using var origin = new Origin(async ctx =>
        {
            ctx.Response.ContentType = "application/json";
            ctx.Response.ContentLength = 10;
            ctx.Response.Headers.RetryAfter = "123";
            if (reason == "encoding") ctx.Response.Headers.ContentEncoding = "gzip";
            await ctx.Response.StartAsync();
            await ctx.Response.Body.FlushAsync();
            if (reason == "timeout")
                await Task.Delay(TimeSpan.FromSeconds(10), ctx.RequestAborted);
            else if (reason == "encoding")
                await ctx.Response.WriteAsync("0123456789");
            else
                ctx.Abort();
        });
        await origin.StartAsync();
        var token = Token();
        var settings = RelaySettings(token, timeout: reason == "timeout" ? 1 : 10);
        await using var host = HostApplication.Build(settings, null, origin.Handler);
        await host.StartAsync();
        using var client = Client(settings);
        using var request = Request("GET", WorkModels, token, Models, Token());
        using var response = await client.SendAsync(request);
        CheckSource(response, status, "host");
        Assert.Null(response.Headers.RetryAfter);
        Assert.Null(response.Content.Headers.ContentType);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(1, origin.Calls);
        await host.StopAsync();
    }

    [Fact]
    public async Task MidStreamFailureClosesClientWithoutExtraBytesOrReplay()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = "data: partial\n\n"u8.ToArray();
        await using var origin = new Origin(async ctx =>
        {
            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.Body.WriteAsync(first, ct);
            await ctx.Response.Body.FlushAsync(ct);
            await release.Task.WaitAsync(ct);
            ctx.Abort();
        });
        await origin.StartAsync();
        var token = Token();
        var settings = RelaySettings(token);
        await using var host = HostApplication.Build(settings, null, origin.Handler);
        await host.StartAsync(ct);
        using var client = Client(settings);
        using var request = Request("POST", WorkChat, token, Chat, Token(), "{}");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        CheckSource(response, 200, "provider");
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[first.Length];
        await input.ReadExactlyAsync(buffer, ct);
        Assert.Equal(first, buffer);
        release.SetResult();
        using var tail = new MemoryStream();
        await Assert.ThrowsAnyAsync<IOException>(() => input.CopyToAsync(tail, ct));
        Assert.Equal(0, tail.Length);
        Assert.Equal(1, origin.Calls);
        await host.StopAsync(ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClientDisconnectOrHostStopCancelsOriginStream(bool stopHost)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var origin = new Origin(async ctx =>
        {
            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.WriteAsync("data: first\n\n", ct);
            await ctx.Response.Body.FlushAsync(ct);
            using var registration = ctx.RequestAborted.Register(() => cancelled.TrySetResult());
            await cancelled.Task.WaitAsync(ct);
        });
        await origin.StartAsync();
        var token = Token();
        var settings = RelaySettings(token);
        await using var host = HostApplication.Build(settings, null, origin.Handler);
        await host.StartAsync(ct);
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, MaxResponseDrainSize = 0 })
            { BaseAddress = new Uri(settings.ListenUrl) };
        using var request = Request("POST", WorkChat, token, Chat, Token(), "{}");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        CheckSource(response, 200, "provider");
        if (stopHost) await host.StopAsync(ct);
        else response.Dispose();
        await cancelled.Task.WaitAsync(ct);
        Assert.Equal(1, origin.Calls);
        if (!stopHost) await host.StopAsync(ct);
    }
}
