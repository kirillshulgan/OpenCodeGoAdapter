using Microsoft.Extensions.Options;
using System.Net;
using System.Net.Http.Json;

namespace Adapter.Tests;

public sealed class ProfileTests : TestApp
{
    private static ProfileSettings SettingsFor(string url, string local = "LOCAL") => new()
    {
        Url = url,
        UpstreamBaseUrl = "https://example.invalid/v1/",
        LocalKeyEnv = local,
        KeyEnvs = ["FIRST", "SECOND"]
    };

    [Theory]
    [InlineData(KeyMode.Auto, "FIRST,SECOND")]
    [InlineData(KeyMode.Priority, "SECOND,FIRST")]
    [InlineData(KeyMode.Pinned, "SECOND")]
    public void SelectionControlsCandidates(KeyMode mode, string expected)
    {
        var s = SettingsFor("http://127.0.0.1/go/v1") with { Selection = mode, SelectedKey = "SECOND" };
        var profile = AdapterProfiles.Create([s], name => name).Single();
        Assert.Equal(expected, string.Join(",", profile.Candidates().Select(k => k.Secret)));
    }

    [Fact]
    public void ProtectedPoolRoundTripAndFailedUpdateRetainsSelection()
    {
        if (!OperatingSystem.IsWindows()) return;
        var paths = new ApplicationPaths(App.Environment.ContentRootPath);
        var store = new ProfileStore(paths);
        var pending = new Dictionary<string, string>();
        var first = ProfileStore.AddSecret(pending, "provider-secret-1");
        var second = ProfileStore.AddSecret(pending, "provider-secret-2");
        var settings = SettingsFor("http://127.0.0.1:5150/go/v1", ProfileStore.AddSecret(pending, "local-secret"))
            with { KeyEnvs = [first, second] };
        var profiles = store.Save([settings], pending);
        var pinned = settings with { Selection = KeyMode.Pinned, SelectedKey = second };
        store.UpdatePool(profiles, 0, pinned, []);
        Assert.Equal("provider-secret-2", Assert.Single(profiles[0].Candidates()).Secret);
        Assert.Throws<InvalidDataException>(() => store.UpdatePool(profiles, 0, pinned with { DisabledKeys = [second] }, []));
        Assert.Equal("provider-secret-2", Assert.Single(AdapterProfiles.Load(paths)[0].Candidates()).Secret);
        foreach (var file in Directory.GetFiles(paths.DirectoryPath))
            Assert.DoesNotContain("-secret", File.ReadAllText(file));
    }

    [Fact]
    public void OnlyExhaustedCountersWithExplicitUnitsDetermineTheWait()
    {
        using var response = new HttpResponseMessage();
        response.Headers.Add("x-ratelimit-remaining-requests", "0");
        response.Headers.Add("x-ratelimit-reset-requests", "2m30s500ms");
        response.Headers.Add("x-ratelimit-remaining-tokens", "200");
        response.Headers.Add("x-ratelimit-reset-tokens", "1h");
        var key = new ProviderKey("dummy");
        Assert.Equal(TimeSpan.FromSeconds(150.5), key.ObserveLimits(response.Headers, "demo"));
    }

    [Fact]
    public void GoUsageRequiresAllExhaustedWindowsToRecover()
    {
        var now = DateTimeOffset.Parse("2026-01-01T10:00:00Z");
        var key = new ProviderKey("dummy");
        using var doc = JsonDocument.Parse("""
            {"usage":{
              "rolling":{"status":"rate-limited","percent":100,"resetsAt":"2026-01-01T12:00:00Z"},
              "weekly":{"status":"rate-limited","percent":100,"resetsAt":"2026-01-01T14:00:00Z"},
              "monthly":{"status":"ok","percent":30,"resetsAt":"2026-02-01T00:00:00Z"}}}
            """);
        key.ApplyGo(doc.RootElement, now);
        Assert.Equal(70, key.Usage().Quota!.Windows[2].Remaining);
        Assert.False(key.TryBegin(now.AddHours(3)));
        Assert.True(key.TryBegin(now.AddHours(4)));
        key.Finish(false);
    }

    [Theory]
    [InlineData(ClientMode.Auto, null, SessionResolutionMethodEnum.Temporary)]
    [InlineData(ClientMode.Auto, "x-opencode-session-id", SessionResolutionMethodEnum.OpenCode)]
    [InlineData(ClientMode.Auto, "x-interaction-id", SessionResolutionMethodEnum.ConversationAnchor)]
    [InlineData(ClientMode.Copilot, "x-opencode-session", SessionResolutionMethodEnum.ConversationAnchor)]
    [InlineData(ClientMode.OpenCode, null, SessionResolutionMethodEnum.ConversationAnchor)]
    [InlineData(ClientMode.Off, "x-opencode-session-id", SessionResolutionMethodEnum.Temporary)]
    public async Task ClientModesAreScoped(ClientMode mode, string? header, SessionResolutionMethodEnum expected)
    {
        async Task<SessionResolutionResult> Resolve(string id)
        {
            var ctx = new DefaultHttpContext();
            var s = SettingsFor("http://127.0.0.1/go/v1") with { Compatibility = mode, Id = id };
            ctx.Features.Set(AdapterProfiles.Create([s], name => name)[0]);
            if (header != null) ctx.Request.Headers[header] = "session-a";
            ctx.Request.Body = new MemoryStream("""{"messages":[{"role":"user","content":"Hello"}]}"""u8.ToArray());
            return await Get<SessionResolver>().ResolveAsync(ctx);
        }
        var a = await Resolve("a");
        Assert.Equal(expected, a.ResolutionMethod);
        Assert.NotEqual(a.SessionId, (await Resolve("b")).SessionId);
    }

    [Theory]
    [InlineData("http://0.0.0.0:5150/v1")]
    [InlineData("http://127.0.0.1:5150/health")]
    [InlineData("http://127.0.0.1:5150/v1?key=x")]
    [InlineData("http://127.0.0.1:5150/v1//models")]
    public void InvalidAddressFailsClosed(string url) =>
        Assert.Throws<InvalidDataException>(() => AdapterProfiles.Create([SettingsFor(url)], s => s));

    [Fact]
    public void RejectsDuplicateRoutesAndOverlappingSecrets()
    {
        var item = SettingsFor("http://127.0.0.1/go/v1");
        Assert.Throws<InvalidDataException>(() => AdapterProfiles.Create([item, item], s => s));
        Assert.Throws<InvalidDataException>(() => AdapterProfiles.Create([item], s => "same"));
        Assert.Throws<InvalidDataException>(() => AdapterProfiles.Create([item], s => null));
    }

    [Fact]
    public void CooldownHonorsRetryAfterAndExpires()
    {
        var key = new ProviderKey("fake");
        var now = DateTimeOffset.UtcNow;
        Assert.True(key.TryBegin(now));
        key.RateLimited(new(now.AddSeconds(12)), 60, now);
        key.Finish(true);
        Assert.False(key.TryBegin(now.AddSeconds(11)));
        Assert.True(key.TryBegin(now.AddSeconds(12)));
        key.Finish(false);
        Assert.Equal(0, key.Usage().Active);
    }

    [Fact]
    public async Task IsolatedRoutesReplayOnceAndRespectCooldown()
    {
        await using var provider = LocalBuilder(App.Environment.ContentRootPath).Build();
        var calls = new List<(string Auth, string Body, string Session, string Path)>();
        provider.Run(async ctx =>
        {
            using var reader = new StreamReader(ctx.Request.Body);
            var auth = ctx.Request.Headers.Authorization.ToString();
            calls.Add((auth, await reader.ReadToEndAsync(),
                ctx.Request.Headers["x-opencode-session"].ToString(), ctx.Request.Path.Value!));
            if (auth == "Bearer FIRST" || auth == "Bearer THIRD")
            {
                ctx.Response.StatusCode = 429;
                ctx.Response.Headers.RetryAfter = auth == "Bearer FIRST" ? "60" : "120";
                return;
            }
            if (auth == "Bearer STREAM")
            {
                ctx.Response.ContentType = "text/event-stream";
                ctx.Response.Headers["x-ratelimit-remaining-tokens"] = "500";
                await ctx.Response.WriteAsync("data: {\"choices\":[{\"delta\":{\"content\":\"OK\"}}]}\n\ndata: [DONE]\n\n");
                return;
            }
            await ctx.Response.WriteAsJsonAsync(new { usage = new { prompt_tokens = 8, completion_tokens = 3 } });
        });
        await provider.StartAsync();
        ProviderAddress = new Uri(provider.Urls.Single() + "/v1/");
        var options = Get<IOptions<OpenCodeAdapterOptions>>().Value;
        options.UseProfiles(AdapterProfiles.Create([SettingsFor("http://127.0.0.1/v1")], s => s));
        App.UseProfileRoutes();
        App.UseRouting();
        App.UseMiddleware<AuthenticationMiddleware>();
        App.MapProxyEndpoints();
        await App.StartAsync();
        var root = App.Urls.Single();
        AdapterProfile Profile(string path, string local, string[] secrets, bool compatible)
        {
            var settings = new ProfileSettings
            {
                Url = root + path, LocalKeyEnv = local, KeyEnvs = secrets,
                UpstreamBaseUrl = provider.Urls.Single() + path + "/",
                Compatibility = compatible ? ClientMode.OpenCode : ClientMode.Off
            };
            return new(settings, local, secrets.Select(s => new ProviderKey(s)).ToArray());
        }
        options.UseProfiles([Profile("/go/v1", "alpha", ["FIRST", "SECOND"], true),
            Profile("/other/v1", "beta", ["THIRD"], false)]);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new(root) };
        client.DefaultRequestHeaders.Authorization = new("Bearer", "alpha");
        client.DefaultRequestHeaders.Add("x-opencode-session", "session-a");
        const string body = """{"messages":[{"role":"user","content":"тест"}]}""";
        Task<HttpResponseMessage> Chat() => client.PostAsync("/go/v1/chat/completions", new StringContent(body));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/other/v1/models")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/v1/models")).StatusCode);
        Assert.Empty(calls);
        Assert.Equal(HttpStatusCode.OK, (await Chat()).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Chat()).StatusCode);
        Assert.Equal(["Bearer FIRST", "Bearer SECOND", "Bearer SECOND"], calls.Select(c => c.Auth));
        Assert.All(calls, c => Assert.Equal((body, "/go/v1/chat/completions"), (c.Body, c.Path)));
        Assert.NotEmpty(calls[0].Session);
        Assert.Single(calls.Select(c => c.Session).Distinct());
        var usage = await client.GetStringAsync("/go/v1/keys/usage");
        Assert.DoesNotContain("SECOND", usage);
        Assert.Contains("\"rateLimited\":1", usage);
        Assert.Contains("\"inputTokens\":16", usage);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "beta");
        Assert.Equal(HttpStatusCode.TooManyRequests,
            (await client.PostAsync("/other/v1/chat/completions", new StringContent(body))).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.GetAsync("/other/v1/models")).StatusCode);
        Assert.Equal(4, calls.Count);
        Assert.Empty(calls[^1].Session);
        Assert.Equal("Bearer THIRD", calls[^1].Auth);
        var two = Profile("/other/v1", "beta", ["THIRD", "FOURTH"], false);
        options.Profiles[1] = new(two.Settings with { Selection = KeyMode.Pinned, SelectedKey = "THIRD" },
            two.LocalKey, two.Keys);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.GetAsync("/other/v1/models")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.GetAsync("/other/v1/models")).StatusCode);
        Assert.Equal(5, calls.Count);
        Assert.Equal("Bearer THIRD", calls[^1].Auth);
        options.Profiles[1] = new(two.Settings with { Selection = KeyMode.Priority, SelectedKey = "THIRD" },
            two.LocalKey, two.Keys);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/other/v1/models")).StatusCode);
        Assert.Equal("Bearer FOURTH", calls[^1].Auth);
        options.Profiles[1] = Profile("/other/v1", "beta", ["THIRD", "STREAM"], false);
        const string toolBody = """{"stream":true,"messages":[],"tools":[{"type":"function"}]}""";
        using var stream = await client.PostAsync("/other/v1/chat/completions", new StringContent(toolBody));
        Assert.Equal("data: {\"choices\":[{\"delta\":{\"content\":\"OK\"}}]}\n\ndata: [DONE]\n\n",
            await stream.Content.ReadAsStringAsync());
        Assert.Equal(toolBody, calls[^2].Body);
        Assert.Equal(toolBody, calls[^1].Body);
        Assert.Equal(500, options.Profiles[1].Keys[1].Usage().Quota!.Windows.Single().Remaining);
        options.Profiles[1] = Profile("/other/v1", "beta", ["FIRST", "THIRD"], false);
        using var exhausted = await client.GetAsync("/other/v1/models");
        Assert.Equal(HttpStatusCode.TooManyRequests, exhausted.StatusCode);
        Assert.InRange(exhausted.Headers.RetryAfter!.Delta!.Value.TotalSeconds, 55, 60);
    }
}
