using OpenCodeGoAdapter.Credentials;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace Adapter.Tests;

public sealed class ProxyTests : TestApp
{
    private const string Chat = "/v1/chat/completions";
    private const string Body = """{"messages":[{"role":"user","content":"Hello"}],"stream":true}""";
    private const string Anchor = "73f8afc8-a537-76aa-a985-8392aa543beb";
    private readonly ConcurrentQueue<(string Session, string Authorization, string Body)> _received = new();
    private readonly TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HttpClient _client = new(new HttpClientHandler { UseProxy = false })
    {
        Timeout = TimeSpan.FromSeconds(80)
    };
    private WebApplication? _provider;

    private async Task Start(RequestDelegate respond)
    {
        _provider = LocalBuilder(App.Environment.ContentRootPath).Build();
        _provider.Run(async context =>
        {
            using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync();
            _received.Enqueue((context.Request.Headers["x-opencode-session"].ToString(),
                context.Request.Headers.Authorization.ToString(), body));
            _arrived.TrySetResult();
            if (context.Request.Path != Chat)
            {
                context.Response.StatusCode = 404;
                return;
            }
            await respond(context);
        });
        await _provider.StartAsync();
        ProviderAddress = new Uri(_provider.Urls.Single() + "/v1/");
        App.UseMiddleware<AuthenticationMiddleware>();
        App.MapProxyEndpoints();
        await Settings.SaveAsync(Settings.Current with { Metrics = new() { ToolCalls = true, CachedTokens = true } });
        await App.StartAsync();
        _client.BaseAddress = new Uri(App.Urls.Single());
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-local-key");
    }

    private Task<HttpResponseMessage> Send(CancellationToken token = default) =>
        _client.PostAsync(Chat, new StringContent(Body, Encoding.UTF8, "application/json"), token);

    private async Task<RequestMetricsSnapshot> Finished(RequestOutcome expected)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (Metrics.HistoryCount == 0)
            await Task.Delay(10, limit.Token);
        var snapshot = Assert.Single(Metrics.GetRecentRequests());
        Assert.Equal(expected, snapshot.Outcome);
        Assert.Equal(0, Metrics.ActiveRequestCount);
        Assert.Equal((Anchor, "Bearer test-provider-key", Body), Assert.Single(_received));
        return snapshot;
    }

    [Fact]
    public async Task SavedKeysRotateForSubsequentRequestsWithoutRestart()
    {
        var store = new CredentialStore(new ApplicationPaths(App.Environment.ContentRootPath));
        var credentials = new CredentialService(store, null, null);
        credentials.Save(credentials.Saved with
        {
            Protection = CredentialProtection.PlainText,
            AdapterKey = "test-local-key", UpstreamApiKey = "test-provider-key"
        });
        Get<Microsoft.Extensions.Options.IOptions<OpenCodeAdapterOptions>>().Value.UseCredentials(credentials);
        await Start(context => context.Response.WriteAsJsonAsync(new { choices = Array.Empty<object>() }));
        using var before = await Send();
        Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        credentials.Save(credentials.Saved with { AdapterKey = "rotated-local", UpstreamApiKey = "rotated-upstream" });
        using var rejected = await Send();
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "rotated-local");
        using var after = await Send();
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
        Assert.Equal(new[] { "Bearer test-provider-key", "Bearer rotated-upstream" },
            _received.Select(r => r.Authorization));
    }

    [Fact]
    public async Task UnauthorizedAndHealthNeverReachProvider()
    {
        await Start(_ => Task.CompletedTask);
        _client.DefaultRequestHeaders.Authorization = null;
        using var denied = await Send();
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        using var health = await _client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        var payload = await health.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(OpenCodeGoAdapter.AdapterVersion.Value, payload.GetProperty("version").GetString());
        Assert.Empty(_received);
        Assert.Equal(0, Metrics.HistoryCount);
    }

    [Fact]
    public async Task ReservedIdeFieldsAreRejectedAfterAuthenticationBeforeChatAndNetwork()
    {
        await Start(_ => Task.CompletedTask);
        using var wrongKey = new HttpRequestMessage(HttpMethod.Get, "/v1/models");
        wrongKey.Headers.Authorization = new("Bearer", "wrong-local");
        wrongKey.Headers.Add(HostProtocol.TargetHeader, "synthetic-marker");
        using var denied = await _client.SendAsync(wrongKey);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

        foreach (var route in new[] { RouteMode.Direct, RouteMode.AdapterHost })
        {
            await Settings.SetPrimaryRouteModeAsync(route);
            foreach (var name in new[] { HostProtocol.TargetHeader, HostProtocol.KeyHeader,
                         HostProtocol.SourceHeader, "x-AdApTeR-future" })
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, Chat)
                {
                    Content = new StringContent(Body, Encoding.UTF8, "application/json")
                };
                request.Headers.TryAddWithoutValidation(name, new[] { "synthetic-marker", "second" });
                using var response = await _client.SendAsync(request);
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.DoesNotContain("synthetic-marker", await response.Content.ReadAsStringAsync());
                Assert.DoesNotContain(response.Headers, h => HostProtocol.IsReserved(h.Key));
            }
            using var models = new HttpRequestMessage(HttpMethod.Get, "/v1/models");
            models.Headers.TryAddWithoutValidation("X-ADAPTER-empty", "");
            using var rejected = await _client.SendAsync(models);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        }
        Assert.Empty(_received);
        Assert.Equal(0, Metrics.HistoryCount);
        Assert.Equal(0, Metrics.ActiveRequestCount);
    }

    [Fact]
    public async Task RepeatedChatsUseOneUpstreamRequestPerTurnAndStableSessions()
    {
        await Start(context => context.Response.WriteAsJsonAsync(new { choices = Array.Empty<object>() }));
        string[] turns = ["Hello", "Hello", "Привет", "Hello"];
        for (var i = 0; i < turns.Length; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Chat)
            {
                Content = JsonContent.Create(new
                {
                    messages = new[]
                    {
                        new { role = "user", content = turns[i] },
                        new { role = "user", content = $"turn-{i}" }
                    }
                })
            };
            request.Headers.Add("x-interaction-id", $"interaction-{i}");
            using var response = await _client.SendAsync(request);
            response.EnsureSuccessStatusCode();
        }

        Assert.Equal(new[] { Anchor, Anchor, "82a1ae17-463b-dd97-54f4-830cd545d0ae", Anchor },
            _received.Select(r => r.Session));
    }

    [Theory]
    [InlineData(400)]
    [InlineData(429)]
    [InlineData(503)]
    public async Task PreservesStatusHeadersAndErrorBody(int status)
    {
        var bytes = Encoding.UTF8.GetBytes("""{"error":{"message":"Ошибка провайдера"}}""");
        await Start(async context =>
        {
            context.Response.StatusCode = status;
            context.Response.ContentType = "application/json";
            context.Response.Headers.RetryAfter = "15";
            await context.Response.Body.WriteAsync(bytes);
        });
        using var response = await Send();
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(15), response.Headers.RetryAfter?.Delta);
        Assert.Equal(bytes, await response.Content.ReadAsByteArrayAsync());
        var snapshot = await Finished(RequestOutcome.HttpError);
        Assert.Equal(status, snapshot.StatusCode);
        Assert.Equal(status == 429 ? 1 : 0, Metrics.GetStatistics().RateLimitedRequests);
    }

    [Fact]
    public async Task DirectToolCallIsVisibleBeforeTheStreamEnds()
    {
        const string first = "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"probe\"}]}}]}\n\n";
        const string last = "data: [DONE]\n\n";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await Start(async context =>
        {
            context.Response.ContentType = "text/event-stream";
            await context.Response.WriteAsync(first, context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            await release.Task.WaitAsync(deadline.Token);
            await context.Response.WriteAsync(last, context.RequestAborted);
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, Chat)
        {
            Content = new StringContent(Body, Encoding.UTF8, "application/json")
        };
        try
        {
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            var bytes = new byte[Encoding.UTF8.GetByteCount(first)];
            await stream.ReadExactlyAsync(bytes, deadline.Token);
            Assert.Equal(first, Encoding.UTF8.GetString(bytes));
            release.TrySetResult();
            using var reader = new StreamReader(stream);
            Assert.Equal(last, await reader.ReadToEndAsync(deadline.Token));
            Assert.Equal(1, (await Finished(RequestOutcome.Success)).ToolCalls);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task ObservingSseDoesNotChangeBytes()
    {
        var stream = Encoding.UTF8.GetBytes(
            ": keepalive\r\n\r\ndata: {\"choices\":[{\"delta\":{\"content\":\"Привет 🌍\"}}]}\n\n" +
            "data: {broken}\n\ndata: {\"choices\":[],\"usage\":{\"completion_tokens\":3}}\r\n\r\ndata: [DONE]\n\n");
        await Start(async context =>
        {
            context.Response.ContentType = "text/event-stream; charset=utf-8";
            foreach (var chunk in stream.Chunk(7))
            {
                await context.Response.Body.WriteAsync(chunk);
                await context.Response.Body.FlushAsync();
            }
        });
        using var response = await Send();
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(stream, await response.Content.ReadAsByteArrayAsync());
        var snapshot = await Finished(RequestOutcome.Success);
        Assert.Equal(stream.Length, snapshot.ResponseBytes);
        Assert.NotNull(snapshot.TTFTSeconds);
        Assert.Equal(3, snapshot.OutputTokens);
        Assert.Equal(0, snapshot.ToolCalls);
    }

    [Theory]
    [InlineData(true, 4096, 8192, false)]
    [InlineData(false, 4096, 8192, false)]
    [InlineData(false, 8192, 4096, true)]
    public async Task JsonInspectionDoesNotChangeDelivery(bool knownLength, int jsonLimit, int sseLimit, bool inspected)
    {
        var options = Get<Microsoft.Extensions.Options.IOptions<OpenCodeAdapterOptions>>().Value;
        options.MaxJsonInspectionSize = jsonLimit;
        options.MaxSseEventSize = sseLimit;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            padding = new string('x', 6000), usage = new { completion_tokens = 27 }
        });
        await Start(async context =>
        {
            context.Response.ContentType = "application/json";
            if (knownLength)
                context.Response.ContentLength = bytes.Length;
            await context.Response.Body.WriteAsync(bytes);
        });
        using var response = await Send();
        Assert.Equal(bytes, await response.Content.ReadAsByteArrayAsync());
        var snapshot = await Finished(RequestOutcome.Success);
        Assert.Equal(inspected ? 27L : (long?)null, snapshot.OutputTokens);
    }

    [Fact]
    public async Task OversizedEventIsForwardedAndNextEventStillInspected()
    {
        var options = Get<Microsoft.Extensions.Options.IOptions<OpenCodeAdapterOptions>>().Value;
        options.MaxSseEventSize = 4096;
        var stream = Encoding.UTF8.GetBytes("data: {\"padding\":\"" + new string('x', 100000) +
            "\",\"usage\":{\"prompt_tokens\":100}}\n\ndata: {\"usage\":{\"completion_tokens\":8}}\n\ndata: [DONE]\n\n");
        await Start(async context =>
        {
            context.Response.ContentType = "text/event-stream";
            await context.Response.Body.WriteAsync(stream);
        });
        using var response = await Send();
        Assert.Equal(stream, await response.Content.ReadAsByteArrayAsync());
        var snapshot = await Finished(RequestOutcome.Success);
        Assert.Null(snapshot.InputTokens);
        Assert.Equal(8, snapshot.OutputTokens);
    }

    [Fact]
    public async Task ShutdownCancelsPendingProviderRequest()
    {
        await Start(WaitForDisconnect);
        var pending = Send();
        await _arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await App.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        using var response = await pending;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        await Finished(RequestOutcome.Cancelled);
    }

    [Fact]
    public async Task ShutdownAfterStreamStartsAbortsWithoutTimeout()
    {
        await Start(async context =>
        {
            context.Response.ContentType = "text/event-stream";
            await context.Response.WriteAsync("data: {}\n\n");
            await context.Response.Body.FlushAsync();
            await WaitForDisconnect(context);
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, Chat)
        {
            Content = new StringContent(Body, Encoding.UTF8, "application/json")
        };
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        await App.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var snapshot = await Finished(RequestOutcome.Cancelled);
        Assert.True(snapshot.IsStreamAborted);
        Assert.Equal(0, Metrics.GetStatistics().TimedOutRequests);
    }

    private static Task WaitForDisconnect(HttpContext context) =>
        Task.Delay(Timeout.Infinite, context.RequestAborted);

    [Fact]
    public async Task ClientCancellationReleasesActiveRequest()
    {
        await Start(WaitForDisconnect);
        using var cancel = new CancellationTokenSource();
        var pending = Send(cancel.Token);
        await _arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await Finished(RequestOutcome.Cancelled);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AdapterDeadlineReturns504()
    {
        await Start(WaitForDisconnect);
        using var response = await Send();
        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.Contains("timeout_error", await response.Content.ReadAsStringAsync());
        await Finished(RequestOutcome.Timeout);
    }

    [Fact]
    public async Task DisconnectBeforeHeadersReturns502()
    {
        await Start(context =>
        {
            context.Abort();
            return Task.CompletedTask;
        });
        using var response = await Send();
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Contains("upstream_error", await response.Content.ReadAsStringAsync());
        await Finished(RequestOutcome.ConnectionError);
    }

    [Fact]
    public async Task DisconnectAfterFirstEventAbortsWithoutAppendingJson()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = "data: hello\n\n"u8.ToArray();
        await Start(async context =>
        {
            context.Response.ContentType = "text/event-stream";
            await context.Response.Body.WriteAsync(first);
            await context.Response.Body.FlushAsync();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(5));
            context.Abort();
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, Chat)
        {
            Content = new StringContent(Body, Encoding.UTF8, "application/json")
        };
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
        var bytes = new byte[first.Length];
        await stream.ReadExactlyAsync(bytes, deadline.Token);
        Assert.Equal(first, bytes);
        release.SetResult();
        await Assert.ThrowsAnyAsync<IOException>(async () =>
            Assert.Fail($"Unexpected bytes or clean EOF: {await stream.ReadAsync(bytes, deadline.Token)}"));
        var snapshot = await Finished(RequestOutcome.StreamAborted);
        Assert.True(snapshot.IsStreamAborted);
    }

    public override async Task DisposeAsync()
    {
        _client.Dispose();
        await App.StopAsync();
        if (_provider != null)
        {
            await _provider.StopAsync();
            await _provider.DisposeAsync();
        }
        await base.DisposeAsync();
    }
}
