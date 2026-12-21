using System.ComponentModel.DataAnnotations;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

// 1. Конфигурация из appsettings.json
builder.Services.AddOptions<OpenCodeAdapterOptions>()
    .BindConfiguration(OpenCodeAdapterOptions.SectionName)
    .ValidateDataAnnotations()
    .ValidateOnStart();

var initialConfig = builder.Configuration
    .GetSection(OpenCodeAdapterOptions.SectionName)
    .Get<OpenCodeAdapterOptions>();

var listenUrl = string.IsNullOrWhiteSpace(initialConfig?.ListenUrl)
    ? "http://127.0.0.1:5150"
    : initialConfig.ListenUrl;

builder.WebHost.UseUrls(listenUrl);

// 2. Логирование
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(options =>
{
    options.SingleLine = true;
    options.TimestampFormat = "HH:mm:ss ";
});
builder.Logging.AddConfiguration(builder.Configuration.GetSection("Logging"));

// 3. HTTP Client для OpenCode Go
builder.Services.AddHttpClient("OpenCodeGo", (sp, client) =>
{
    var options = sp.GetRequiredService<IOptions<OpenCodeAdapterOptions>>().Value;

    client.BaseAddress = new Uri(options.UpstreamBaseUrl);
    client.Timeout = Timeout.InfiniteTimeSpan;
    client.DefaultRequestHeaders.Authorization =
        new AuthenticationHeaderValue("Bearer", options.UpstreamApiKey);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("OpenCodeGoAdapter/1.0");
})
.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    AllowAutoRedirect = false,
    UseCookies = false,
    ConnectTimeout = TimeSpan.FromSeconds(30),
    PooledConnectionLifetime = TimeSpan.FromMinutes(10)
});

var app = builder.Build();
var logger = app.Logger;
var adapterOptions = app.Services.GetRequiredService<IOptions<OpenCodeAdapterOptions>>().Value;

logger.LogInformation("OpenCode Go Adapter is running at {ListenUrl}/v1", listenUrl.TrimEnd('/'));

// Health check
app.MapGet("/health", () => Results.Ok(new { status = "ok", version = "1.0.0" }));

// Авторизация локального клиента
app.Use(async (context, next) =>
{
    if (!context.Request.Path.StartsWithSegments("/v1"))
    {
        await next();
        return;
    }

    var authHeader = context.Request.Headers.Authorization.ToString();
    var expected = $"Bearer {adapterOptions.AdapterKey}";

    if (!CryptographicOperations.FixedTimeEquals(
        Encoding.UTF8.GetBytes(authHeader),
        Encoding.UTF8.GetBytes(expected)))
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await context.Response.WriteAsJsonAsync(new
        {
            error = new { message = "Invalid adapter key.", type = "authentication_error" }
        });
        return;
    }

    await next();
});

// Список моделей
app.MapGet("/v1/models", async (HttpContext context, IHttpClientFactory factory) =>
{
    await ForwardAsync(context, factory, HttpMethod.Get, "models", null);
});

// Генерация ответов
app.MapPost("/v1/chat/completions", async (HttpContext context, IHttpClientFactory factory) =>
{
    var sessionId = await ResolveSessionIdAsync(context);
    await ForwardAsync(context, factory, HttpMethod.Post, "chat/completions", sessionId);
});

await app.RunAsync();

// --- Проксирование запросов ---

async Task ForwardAsync(
    HttpContext context,
    IHttpClientFactory factory,
    HttpMethod method,
    string endpoint,
    string? sessionId)
{
    var cancellationToken = context.RequestAborted;
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    timeout.CancelAfter(TimeSpan.FromMinutes(30));
    var token = timeout.Token;

    try
    {
        using var client = factory.CreateClient("OpenCodeGo");
        using var request = new HttpRequestMessage(method, endpoint);

        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            request.Headers.Add("x-opencode-session", sessionId);
            logger.LogInformation("Chat Session: {SessionId}", sessionId);
        }

        if (method == HttpMethod.Post)
        {
            request.Content = new StreamContent(context.Request.Body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json")
            {
                CharSet = "utf-8"
            };

            if (context.Request.ContentLength is long length)
            {
                request.Content.Headers.ContentLength = length;
            }
        }

        foreach (var accept in context.Request.Headers.Accept)
        {
            if (!string.IsNullOrWhiteSpace(accept))
            {
                request.Headers.TryAddWithoutValidation("Accept", accept);
            }
        }

        using var response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            token);

        context.Response.StatusCode = (int)response.StatusCode;
        context.Response.ContentType = response.Content.Headers.ContentType?.ToString() ?? "application/json";

        if (response.Headers.RetryAfter is not null)
        {
            context.Response.Headers.RetryAfter = response.Headers.RetryAfter.ToString();
        }

        var isStreaming = response.Content.Headers.ContentType?.MediaType == "text/event-stream";
        if (isStreaming)
        {
            context.Response.Headers.CacheControl = "no-cache";
        }

        await using var source = await response.Content.ReadAsStreamAsync(token);
        var buffer = new byte[8192];

        while (true)
        {
            var count = await source.ReadAsync(buffer.AsMemory(), token);
            if (count == 0)
                break;

            await context.Response.Body.WriteAsync(buffer.AsMemory(0, count), token);
            if (isStreaming)
            {
                await context.Response.Body.FlushAsync(token);
            }
        }

        await context.Response.Body.FlushAsync(token);
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
    {
        logger.LogInformation("Client cancelled request.");
    }
    catch (OperationCanceledException)
    {
        logger.LogWarning("Upstream request timed out.");
        if (!context.Response.HasStarted)
        {
            context.Response.StatusCode = StatusCodes.Status504GatewayTimeout;
            await context.Response.WriteAsJsonAsync(new
            {
                error = new { message = "OpenCode Go timed out.", type = "timeout_error" }
            });
        }
    }
    catch (Exception ex)
    {
        logger.LogError("Upstream error: {Message}", ex.Message);
        if (!context.Response.HasStarted)
        {
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
            await context.Response.WriteAsJsonAsync(new
            {
                error = new { message = "OpenCode Go connection failed.", type = "upstream_error" }
            });
        }
    }
}

// --- Извлечение SessionId ---

static async Task<string> ResolveSessionIdAsync(HttpContext context)
{
    var request = context.Request;
    request.EnableBuffering();

    try
    {
        using var doc = await JsonDocument.ParseAsync(request.Body, cancellationToken: context.RequestAborted);
        var root = doc.RootElement;

        if (root.TryGetProperty("messages", out var messages) && messages.ValueKind == JsonValueKind.Array)
        {
            foreach (var msg in messages.EnumerateArray())
            {
                if (msg.TryGetProperty("role", out var role) && role.GetString() == "user")
                {
                    if (msg.TryGetProperty("content", out var content))
                    {
                        string? text = null;

                        if (content.ValueKind == JsonValueKind.String)
                        {
                            text = content.GetString();
                        }
                        else if (content.ValueKind == JsonValueKind.Array)
                        {
                            // Поддержка OpenAI-формата content: [{ type: "text", text: "..." }]
                            foreach (var part in content.EnumerateArray())
                            {
                                if (part.TryGetProperty("text", out var t))
                                {
                                    text = t.GetString();
                                    break;
                                }
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            return HashToGuid($"conversation-anchor:{text}");
                        }
                    }
                }
            }
        }
    }
    catch
    {
        // При ошибке разбора JSON переходим к запасному варианту
    }
    finally
    {
        request.Body.Position = 0;
    }

    var interactionId = request.Headers["x-interaction-id"].ToString();
    if (!string.IsNullOrWhiteSpace(interactionId))
    {
        return HashToGuid($"interaction:{interactionId}");
    }

    return Guid.NewGuid().ToString("D");
}

static string HashToGuid(string input)
{
    var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
    return new Guid(hash.AsSpan(0, 16)).ToString("D");
}

public sealed class OpenCodeAdapterOptions
{
    public const string SectionName = "OpenCodeAdapter";

    [Required(AllowEmptyStrings = false, ErrorMessage = "AdapterKey must be specified.")]
    public string AdapterKey { get; set; } = string.Empty;

    [Required(AllowEmptyStrings = false, ErrorMessage = "UpstreamApiKey must be specified.")]
    public string UpstreamApiKey { get; set; } = string.Empty;

    [Required(AllowEmptyStrings = false)]
    public string UpstreamBaseUrl { get; set; } = "https://opencode.ai/zen/go/v1/";

    [Required(AllowEmptyStrings = false)]
    public string ListenUrl { get; set; } = "http://127.0.0.1:5150";
}