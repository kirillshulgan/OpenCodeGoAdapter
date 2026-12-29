using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenCodeGoAdapter;
using OpenCodeGoAdapter.Host;
using OpenCodeGoAdapter.Proxy;

namespace Adapter.Host.Tests;

public sealed partial class HostTests
{
    private const string Models = "https://provider.invalid/api/v1/models";
    private const string Chat = "https://provider.invalid/api/v1/chat/completions";
    private const string CheckModels = "/host/v1/check/models";
    private const string Status = "/host/v1/status";
    private const string WorkChat = "/host/v1/chat/completions";
    private static string Token() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private static DeviceSettings Device(string token, params DestinationSettings[] permissions) =>
        new() { TokenSha256 = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token))),
            Permissions = permissions };
    private static DestinationSettings Rule(string operation, string target) =>
        new() { Operation = operation, TargetUrl = target };

    private HostSettings LoadDevices(params DeviceSettings[] devices)
    {
        var settings = new HostSettings { ListenUrl = Url(FreePort()), Devices = devices };
        File.WriteAllText(Config, JsonSerializer.Serialize(settings));
        return HostSettings.Load(["--config", Config]);
    }

    [Theory]
    [InlineData("models", "http://provider.invalid/v1/models")]
    [InlineData("models", "https://127.0.0.1/v1/models")]
    [InlineData("models", "https://[::1]/v1/models")]
    [InlineData("models", "https://localhost/v1/models")]
    [InlineData("models", "https://*.invalid/v1/models")]
    [InlineData("models", "https://provider.invalid:0/v1/models")]
    [InlineData("models", "https://provider.invalid/api/../v1/models")]
    [InlineData("models", Models + "?q=1")]
    [InlineData("models", Chat)]
    [InlineData("chat", Models)]
    [InlineData("usage", "https://provider.invalid/v1/usage")]
    [InlineData("other", Models)]
    public void InvalidPermissionPreventsStartup(string operation, string url) =>
        Assert.Throws<InvalidDataException>(() => LoadDevices(Device(Token(), Rule(operation, url))));

    [Fact]
    public void DuplicateDevicesAndPermissionsAreNotMerged()
    {
        var token = Token();
        var a = Device(token, Rule("models", Models));
        var b = Device(token, Rule("chat", Chat));
        Assert.Throws<InvalidDataException>(() => LoadDevices(a, b));
        Assert.Throws<InvalidDataException>(() => LoadDevices(Device(token, Rule("models", Models),
            Rule("models", "https://PROVIDER.invalid:443/api/v1/models"))));
        Assert.Throws<InvalidDataException>(() => LoadDevices([null!]));
        Assert.Throws<InvalidDataException>(() => LoadDevices(Device(token, [null!])));
        Assert.Throws<InvalidDataException>(() => LoadDevices(
            new DeviceSettings { TokenSha256 = new string('z', 64), Permissions = [] }));
    }

    private static HttpClient Client(HostSettings settings) =>
        new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
            { BaseAddress = new Uri(settings.ListenUrl), Timeout = TimeSpan.FromSeconds(10) };

    private static HttpRequestMessage Request(string method, string path, string? token = null,
        string? target = null, string? key = null, string? body = null)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (token != null) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        if (target != null) request.Headers.Add(HostProtocol.TargetHeader, target);
        if (key != null) request.Headers.Add(HostProtocol.KeyHeader, key);
        if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return request;
    }

    private static async Task Expect(HttpClient client, HttpRequestMessage request, int status)
    {
        using (request)
        using (var response = await client.SendAsync(request))
        {
            Assert.Equal(status, (int)response.StatusCode);
            Assert.Equal("host", Assert.Single(response.Headers.GetValues(HostProtocol.SourceHeader)));
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Empty(await response.Content.ReadAsByteArrayAsync());
        }
    }

    [Fact]
    public async Task HealthStatusAndChecksNeverInvokeForwarding()
    {
        var a = Token();
        var b = Token();
        var settings = LoadDevices(Device(a, Rule("models", Models)),
            Device(b, Rule("chat", Chat), Rule("usage", HostProtocol.GoUsageUrl)));
        var calls = 0;
        await using var app = HostApplication.Build(settings, (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        });
        await app.StartAsync();
        using var client = Client(settings);
        await Expect(client, Request("GET", "/internal/health"), 204);
        await Expect(client, Request("GET", "/internal/health", a), 400);
        await Expect(client, Request("GET", Status), 401);
        await Expect(client, Request("GET", Status, Token()), 401);
        await Expect(client, Request("GET", Status, settings.Devices[0].TokenSha256), 401);
        await Expect(client, Request("GET", Status, a + ", Bearer " + b), 401);
        var duplicate = Request("GET", Status, a);
        duplicate.Headers.TryAddWithoutValidation("Authorization", "Bearer " + a);
        await Expect(client, duplicate, 401);
        await Expect(client, Request("GET", Status, a, Models), 400);
        await Expect(client, Request("GET", Status, a, key: Token()), 400);
        await Expect(client, Request("GET", Status, a, body: "{}"), 400);
        await Expect(client, Request("GET", Status + "?q=1", a), 400);
        await Expect(client, Request("POST", Status, a), 405);
        using var status = Request("GET", Status, a);
        using var response = await client.SendAsync(status);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(2, payload.RootElement.EnumerateObject().Count());
        Assert.Equal(1, payload.RootElement.GetProperty("protocolVersion").GetInt32());
        Assert.Equal(AdapterVersion.Value, payload.RootElement.GetProperty("version").GetString());

        await Expect(client, Request("POST", CheckModels, a, "https://PROVIDER.invalid:443/api/v1/models"), 204);
        await Expect(client, Request("POST", CheckModels, b, Models), 403);
        await Expect(client, Request("POST", "/host/v1/check/chat", a, Chat), 403);
        await Expect(client, Request("POST", "/host/v1/check/chat", b, Chat), 204);
        await Expect(client, Request("POST", "/host/v1/check/usage", b, HostProtocol.GoUsageUrl), 204);
        await Expect(client, Request("POST", CheckModels, a, Chat), 403);
        await Expect(client, Request("POST", CheckModels, a, Models, Token()), 400);
        await Expect(client, Request("POST", CheckModels, a, Models, body: "{}"), 400);
        await Expect(client, Request("GET", CheckModels, a, Models), 405);
        Assert.Equal(0, calls);
        await app.StopAsync();
    }

    [Fact]
    public async Task RejectedWorkCannotReachProviderBoundary()
    {
        var token = Token();
        var other = Token();
        var key = Token();
        var settings = LoadDevices(Device(token, Rule("models", Models), Rule("chat", Chat)), Device(other));
        var calls = 0;
        await using var app = HostApplication.Build(settings, (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        });
        await app.StartAsync();
        using var client = Client(settings);
        const string path = "/host/v1/models";
        await Expect(client, Request("GET", path, Token(), Models, key), 401);
        await Expect(client, Request("GET", path, other, Models, key), 403);
        await Expect(client, Request("POST", path, token, Models, key), 405);
        await Expect(client, Request("GET", path, token, Models), 400);
        await Expect(client, Request("GET", path, token, Models, token), 400);
        await Expect(client, Request("GET", path, token, Models, key, "{}"), 400);
        await Expect(client, Request("GET", path, token, key: key), 400);
        foreach (var url in new[] { Models + "?q=1", Models + "#x", Models + "," + Models,
            "https://user@provider.invalid/api/v1/models", "https://provider.invalid/api/./v1/models",
            "https://provider.invalid/api/%761/models", "https://127.0.0.1/api/v1/models" })
            await Expect(client, Request("GET", path, token, url, key), 400);
        foreach (var url in new[] { Models.Replace("api", "API"), Models.Replace(".invalid", ".invalid:8443"),
            Models.Replace("provider", "sub.provider"), Chat, Models + "/more" })
            await Expect(client, Request("GET", path, token, url, key), 403);
        foreach (var name in new[] { HostProtocol.TargetHeader, HostProtocol.KeyHeader,
            HostProtocol.SourceHeader, "x-adapter-unknown" })
        {
            var invalid = Request("GET", path, token, Models, key);
            invalid.Headers.Add(name, name == HostProtocol.TargetHeader ? Models : key);
            await Expect(client, invalid, 400);
        }
        await Expect(client, Request("POST", WorkChat, token, Chat, key), 400);
        var wrongType = Request("POST", WorkChat, token, Chat, key);
        wrongType.Content = new StringContent("{}");
        await Expect(client, wrongType, 400);
        foreach (var name in new[] { "Accept", "x-opencode-session" })
        {
            var invalid = Request("POST", WorkChat, token, Chat, key, "{}");
            invalid.Headers.TryAddWithoutValidation(name, "invalid");
            await Expect(client, invalid, 400);
        }
        Assert.Equal(0, calls);
        await app.StopAsync();
    }

    [Fact]
    public async Task FreshProviderRequestsContainOnlyAttemptCredentialsAndAllowedFields()
    {
        var token = Token();
        var session = Guid.NewGuid().ToString("D");
        var settings = LoadDevices(Device(token, Rule("models", Models), Rule("chat", Chat),
            Rule("usage", HostProtocol.GoUsageUrl)));
        var calls = 0;
        var key = "";
        const string body = """{ "stream": true, "test": "тест" }""";
        await using var app = HostApplication.Build(settings, async (response, message, ct) =>
        {
            var attempt = Interlocked.Increment(ref calls);
            Assert.Equal(attempt == 2 ? HttpMethod.Post : HttpMethod.Get, message.Method);
            Assert.Equal(attempt switch { 1 => Models, 2 => Chat, _ => HostProtocol.GoUsageUrl },
                message.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer", message.Headers.Authorization!.Scheme);
            Assert.True(key == message.Headers.Authorization.Parameter);
            Assert.All(message.Headers, field => Assert.True(field.Key == "Authorization" ||
                HostProtocol.CanCopyRequestHeader(field.Key)));
            if (attempt == 2)
            {
                Assert.Equal(session, Assert.Single(message.Headers.GetValues("x-opencode-session")));
                Assert.Equal("text/event-stream", Assert.Single(message.Headers.Accept).MediaType);
                Assert.Equal("application/json", message.Content!.Headers.ContentType!.MediaType);
                Assert.Equal(Encoding.UTF8.GetBytes(body), await message.Content.ReadAsByteArrayAsync(ct));
            }
            else
            {
                Assert.Null(message.Content);
                Assert.False(message.Headers.Contains("x-opencode-session"));
            }
            response.StatusCode = 204;
        });
        await app.StartAsync();
        using var client = Client(settings);
        foreach (var (op, url) in new[] { (HostOperation.Models, Models), (HostOperation.Chat, Chat),
            (HostOperation.GoUsage, HostProtocol.GoUsageUrl) })
        {
            key = Token();
            var route = HostProtocol.Route(op);
            var request = Request(route.Method.Method, route.Path, token, url, key, op == HostOperation.Chat ? body : null);
            foreach (var name in new[] { "Cookie", "Proxy-Authorization", "X-Forwarded-For", "X-Extra" })
                request.Headers.TryAddWithoutValidation(name, "synthetic-marker");
            if (op == HostOperation.Chat)
            {
                request.Headers.Add("Accept", "text/event-stream");
                request.Headers.Add("x-opencode-session", session);
            }
            await Expect(client, request, 204);
        }
        Assert.Equal(3, calls);
        await app.StopAsync();
    }

    [Fact]
    public async Task ProcessDoesNotLogRequestDataOrPersistAttempts()
    {
        var token = Token();
        var key = Token();
        var settings = LoadDevices(Device(token, Rule("chat", Chat)));
        var before = File.ReadAllBytes(Config);
        using var process = Start();
        try
        {
            var first = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal($"AdapterHost {AdapterVersion.Value} listening on {settings.ListenUrl}", first);
            using var client = Client(settings);
            const string body = """{"test":"synthetic-marker"}""";
            await Expect(client, Request("POST", "/host/v1/check/chat", token, Chat), 204);
            await Expect(client, Request("POST", WorkChat, token, Chat, body: body), 400);
            await Expect(client, Request("POST", WorkChat, token, Models, key, body), 403);
            await Expect(client, Request("POST", WorkChat, key, Chat, key, body), 401);
        }
        finally
        {
            if (!process.HasExited) process.Kill(true);
            await process.WaitForExitAsync();
        }
        Assert.True(string.IsNullOrWhiteSpace(await process.StandardOutput.ReadToEndAsync()));
        Assert.True(string.IsNullOrWhiteSpace(await process.StandardError.ReadToEndAsync()));
        Assert.True(before.SequenceEqual(File.ReadAllBytes(Config)));
        Assert.Single(_root.GetFileSystemInfos());
    }

    [Fact]
    public async Task RealHostReloadsRevocationsOnRestart()
    {
        var token = Token();
        var original = LoadDevices(Device(token, Rule("models", Models)));
        using var client = Client(original);
        foreach (var expected in new[] { 204, 403, 401 })
        {
            var current = HostSettings.Load(["--config", Config]);
            await using var app = HostApplication.Build(current);
            await app.StartAsync();
            File.WriteAllText(Config, JsonSerializer.Serialize(new HostSettings
                { ListenUrl = original.ListenUrl, Devices = expected == 204 ? [Device(token)] : [] }));
            await Expect(client, Request("POST", CheckModels, token, Models), expected);
            await app.StopAsync();
        }
        Assert.Single(_root.GetFileSystemInfos());
    }
}
