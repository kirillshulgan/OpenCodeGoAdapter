using Microsoft.Extensions.Options;
using System.Net;
using System.Net.Http.Headers;

namespace Adapter.Tests;

// Exercise public behavior before separating the CLI and the server.
public sealed class StageZeroTests : TestApp
{
    [Fact]
    public async Task ProfileRoutingIsolatedAcrossProvidersDespiteSpoofedHost()
    {
        await using var a = LocalBuilder(App.Environment.ContentRootPath).Build();
        await using var b = LocalBuilder(App.Environment.ContentRootPath).Build();
        var calls = new System.Collections.Concurrent.ConcurrentQueue<string>();
        void MapProvider(WebApplication provider, string name)
        {
            provider.Run(async context =>
            {
                calls.Enqueue($"{name} {context.Request.Path}{context.Request.QueryString} {context.Request.Headers.Authorization}");
                await context.Response.WriteAsJsonAsync(new { provider = name });
            });
        }
        MapProvider(a, "alpha");
        MapProvider(b, "beta");
        await a.StartAsync();
        await b.StartAsync();
        ProviderAddress = new Uri(a.Urls.Single());

        var options = Get<IOptions<OpenCodeAdapterOptions>>().Value;
        AdapterProfile Profile(string origin, string name, WebApplication provider)
        {
            var settings = new ProfileSettings
            {
                Url = $"{origin}/{name}/v1", LocalKeyEnv = "LOCAL", KeyEnvs = ["PROVIDER"],
                UpstreamBaseUrl = provider.Urls.Single() + $"/api/{name}/v1/"
            };
            return new(settings, $"local-{name}", [new ProviderKey($"provider-{name}")]);
        }

        // Port zero is assigned by Kestrel on startup.
        options.UseProfiles([Profile("http://127.0.0.1", "alpha", a)]);
        App.UseProfileRoutes();
        App.UseRouting();
        App.UseMiddleware<AuthenticationMiddleware>();
        App.MapProxyEndpoints();
        await App.StartAsync();
        var origin = App.Urls.Single();
        options.UseProfiles([Profile(origin, "alpha", a), Profile(origin, "beta", b)]);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new(origin) };
        client.DefaultRequestHeaders.Host = "example.invalid:9999";
        client.DefaultRequestHeaders.Add("X-Forwarded-Host", "other.invalid");
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "192.0.2.1");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "local-alpha");
        using var wrong = await client.GetAsync("/beta/v1/models");
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        using var missing = await client.GetAsync("/alphabeta/v1/models");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Empty(calls);

        foreach (var name in new[] { "alpha", "beta", "alpha" })
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", $"local-{name}");
            using var response = await client.GetAsync($"/{name}/v1/models?target=ignored");
            response.EnsureSuccessStatusCode();
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(name, body.RootElement.GetProperty("provider").GetString());
        }
        Assert.Equal(new[]
        {
            "alpha /api/alpha/v1/models Bearer provider-alpha",
            "beta /api/beta/v1/models Bearer provider-beta",
            "alpha /api/alpha/v1/models Bearer provider-alpha"
        }, calls.ToArray());
    }

    [Fact]
    public void SamePathAndPortOnDifferentLoopbackIpsUsesSocketAddress()
    {
        ProfileSettings SettingsAt(string ip) => new()
        {
            Url = $"http://{ip}:5150/v1", UpstreamBaseUrl = "https://mock.invalid/",
            LocalKeyEnv = "LOCAL", KeyEnvs = ["PROVIDER"]
        };
        var profiles = AdapterProfiles.Create([SettingsAt("127.0.0.1"), SettingsAt("127.0.0.2")], id => id);
        var context = new DefaultHttpContext();
        context.Connection.LocalPort = 5150;
        context.Connection.LocalIpAddress = IPAddress.Parse("127.0.0.2");
        context.Request.Host = new HostString("127.0.0.1", 5150);
        Assert.False(profiles[0].Matches(context.Connection.LocalIpAddress, context.Connection.LocalPort));
        Assert.True(profiles[1].Matches(context.Connection.LocalIpAddress, context.Connection.LocalPort));
    }
}
