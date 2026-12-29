using System.Net;
using System.Security.Cryptography;
using OpenCodeGoAdapter.Configuration.Enum;
using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Hosting;

namespace Adapter.Tests;

public sealed partial class ServerLifecycleTests
{
    [Theory]
    [InlineData("provider", 200)]
    [InlineData("host", 429)]
    [InlineData("unknown", 502)]
    [InlineData("disconnect", 502)]
    public async Task HostDebugLogAndMetricsContainNoCredentialsOrPayload(string source, int expected)
    {
        if (!OperatingSystem.IsWindows()) return;
        var port = FreePort();
        const string local = "synthetic-local-acceptance";
        const string provider = "synthetic-provider-acceptance";
        const string prompt = "synthetic-prompt-acceptance";
        const string tool = "synthetic-tool-result-acceptance";
        const string output = "synthetic-output-acceptance";
        var device = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var body = JsonSerializer.Serialize(new
        {
            model = "sample-model",
            messages = new[] { new { role = "user", content = prompt }, new { role = "tool", content = tool } }
        });
        var direct = new ProbeHandler(provider);
        var host = new RemoteHandler
        {
            Work = async (request, _, token) =>
            {
                Assert.True(request.Headers.Authorization?.Parameter == device);
                Assert.True(request.Headers.GetValues(HostProtocol.KeyHeader).SequenceEqual([provider]));
                Assert.False(request.Headers.Contains("x-interaction-id"));
                Assert.True(body == await request.Content!.ReadAsStringAsync(token));
                if (source == "disconnect") throw new HttpRequestException($"{device} {provider} {body}");
                var response = new HttpResponseMessage(source == "host" ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { text = output }), Encoding.UTF8, "application/json")
                };
                response.Headers.Add(HostProtocol.SourceHeader, source);
                response.Headers.Add("X-Adapter-Debug", device);
                return response;
            }
        };
        await using var server = new AdapterServer(() => Builder(port), services =>
        {
            services.AddSingleton(new CredentialService(new CredentialStore(Paths), local, provider));
            services.PostConfigure<OpenCodeAdapterOptions>(o => o.UpstreamBaseUrl = "https://provider.invalid/v1/");
            services.AddHttpClient(DirectTransport.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => direct);
            services.AddHttpClient(HostConnectionService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => host);
        });
        Assert.Equal(ServerState.Running, (await server.StartAsync()).State);
        var services = server.RunningServices!;
        var settings = server.Settings!;
        await settings.SaveAsync(settings.Current with
        {
            LogMode = LogModeEnum.Debug, PrimaryRouteMode = RouteMode.AdapterHost,
            Diagnostics = settings.Current.Diagnostics with { ShowInteractionId = true, ShowRequestPath = true }
        });
        using var subscription = services.GetRequiredService<AdapterLogger>().Subscribe();
        var saved = await services.GetRequiredService<HostConnectionService>()
            .SaveAsync(HostConnection.Create(OriginalHost, device), [], default);
        Assert.Equal(HostCheckStatus.Success, saved.Status);
        using var input = new HttpRequestMessage(HttpMethod.Post, Url(port) + "/v1/chat/completions")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        input.Headers.Authorization = new("Bearer", local);
        // Even a token accidentally pasted into otherwise loggable metadata must not be retained.
        input.Headers.Add("x-interaction-id", device);
        using var response = await _client.SendAsync(input);
        Assert.Equal(expected, (int)response.StatusCode);
        Assert.Equal(source == "provider", (await response.Content.ReadAsStringAsync()).Contains(output));
        Assert.DoesNotContain(response.Headers, h => HostProtocol.IsReserved(h.Key));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var delivered = new List<AdapterLogEntry>();
        do { delivered.Add(await subscription.Reader.ReadAsync(timeout.Token)); }
        while (!delivered[^1].IsRequest);
        var entries = server.History!.GetSnapshot();
        var logged = Assert.Single(entries, e => e.IsRequest);
        Assert.Equal(expected, logged.Request!.StatusCode);
        Assert.Equal("sample-model", logged.Request.Model);
        Assert.True(logged.Request.InteractionId == null, "Device-shaped interaction ID was retained.");
        var formatter = services.GetRequiredService<RequestLogFormatter>();
        var diagnostics = string.Join("\n", entries.Select(e => formatter.FormatLine(e, settings.Current))) +
            JsonSerializer.Serialize(entries) + JsonSerializer.Serialize(delivered) +
            JsonSerializer.Serialize(Assert.Single(server.Metrics!.GetRecentRequests()));
        foreach (var marker in new[] { device, local, provider, prompt, tool, output, "Authorization", "X-Adapter-" })
            Assert.False(diagnostics.Contains(marker, StringComparison.OrdinalIgnoreCase), "Sensitive diagnostics.");
        Assert.Equal(1, host.Calls);
        Assert.Equal(0, direct.Calls);
    }

    [Fact]
    public async Task MissingDeviceBlobAfterRestartKeepsLocalQuotaAndBlocksAllRemoteOperations()
    {
        if (!OperatingSystem.IsWindows()) return;
        var port = FreePort();
        SaveProfiles(port);
        var settings = AdapterProfiles.Load(Paths).Single().Settings with
        {
            RouteMode = RouteMode.AdapterHost, Quota = QuotaSource.Go,
            UpstreamBaseUrl = "https://opencode.ai/zen/go/v1/"
        };
        new ProfileStore(Paths).Save([settings], []);
        var direct = new ProbeHandler("one");
        var host = new RemoteHandler
        {
            Work = (request, _, _) =>
            {
                Assert.Equal(OriginalHost + "/host/v1/usage", request.RequestUri!.AbsoluteUri);
                var reply = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(UsageJson) };
                reply.Headers.Add(HostProtocol.SourceHeader, "provider");
                return Task.FromResult(reply);
            }
        };
        await using var server = new AdapterServer(() => Builder(port), services =>
        {
            services.AddHttpClient(DirectTransport.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => direct);
            services.AddHttpClient(HostConnectionService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => host);
        });
        Assert.Equal(ServerState.Running, (await server.StartAsync()).State);
        await SaveHostAsync(server, OriginalHost, 'a');
        AdapterProfile Profile() => Assert.Single(server.RunningServices!.GetRequiredService<AdapterProfile[]>());
        IProviderChecks Checks() => server.RunningServices!.GetRequiredService<IProviderChecks>();
        await ProfileManager.RefreshQuotaAsync(Profile(), Checks(), default, 0);
        Assert.Equal(1, host.Calls);
        Assert.NotNull(Profile().Keys[0].Usage().Quota);
        _client.DefaultRequestHeaders.Authorization = new("Bearer", "local-test");
        var usageUrl = settings.Url + "/keys/usage";
        var previous = await _client.GetStringAsync(usageUrl);
        Assert.Contains("\"remaining\":76", previous);
        await server.StopAsync();
        // Only this test's temporary Host blob is removed. Keep the manifest and provider keys.
        File.Delete(Assert.Single(Directory.GetFiles(_root.FullName, "dpapi_host_*.bin")));
        Assert.Equal(ServerState.Running, (await server.StartAsync()).State);
        Assert.Equal(previous, await _client.GetStringAsync(usageUrl));
        using var health = await _client.GetAsync(Url(port) + "/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Equal(503, (await ProfileModels.LoadAsync(Profile(), default)).Result.HttpStatus);
        using var chat = await _client.PostAsync(settings.Url + "/chat/completions", new StringContent("{}"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, chat.StatusCode);
        Assert.True(server.RunningServices!.GetRequiredService<HostConnectionService>().ReadFailed);
        await ProfileManager.RefreshQuotaAsync(Profile(), Checks(), default);
        var usage = Profile().Keys[0].Usage();
        Assert.True(usage.Stale);
        Assert.Equal(76, usage.Quota!.Windows[0].Remaining);
        Assert.All(Profile().Keys, k => Assert.Equal(0, k.Usage().Attempts));
        Assert.Equal(1, host.Calls);
        Assert.Equal(0, direct.Calls);
    }
}
