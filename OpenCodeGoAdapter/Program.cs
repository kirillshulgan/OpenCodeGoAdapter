using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

var builder = WebApplication.CreateBuilder(args);

builder.WebHost.UseUrls("http://127.0.0.1:5150");

builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(options =>
{
    options.SingleLine = true;
    options.TimestampFormat = "HH:mm:ss ";
});

builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.Logging.AddFilter("System.Net.Http", LogLevel.Warning);

var apiKey = Environment.GetEnvironmentVariable("OPENCODE_API_KEY");

if (string.IsNullOrWhiteSpace(apiKey))
{
    Console.Error.WriteLine(
        "Environment variable OPENCODE_API_KEY is not configured.");

    return;
}

var localKey = Environment.GetEnvironmentVariable(
    "OPENCODE_ADAPTER_KEY");

if (string.IsNullOrWhiteSpace(localKey))
{
    Console.Error.WriteLine(
        "Environment variable OPENCODE_ADAPTER_KEY is not configured.");

    return;
}

// Один запуск адаптера = один диалог.
var sessionId = Guid.NewGuid().ToString();

builder.Services.AddHttpClient("OpenCodeGo", client =>
{
    client.BaseAddress = new Uri(
        "https://opencode.ai/zen/go/v1/");

    client.Timeout = Timeout.InfiniteTimeSpan;

    client.DefaultRequestHeaders.Authorization =
        new AuthenticationHeaderValue("Bearer", apiKey);

    client.DefaultRequestHeaders.UserAgent.ParseAdd(
        "OpenCodeGoAdapter/1.0");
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

logger.LogInformation("OpenCode Go Adapter started");
logger.LogInformation("Endpoint: http://127.0.0.1:5150/v1");
logger.LogInformation("Session: {SessionId}", sessionId);

// Проверка работоспособности приложения.
app.MapGet("/health", () => Results.Ok(new
{
    status = "ok",
    version = "1.0.0"
}));

// Авторизация локального клиента.
app.Use(async (context, next) =>
{
    if (!context.Request.Path.StartsWithSegments("/v1"))
    {
        await next();
        return;
    }

    var authorization =
        context.Request.Headers.Authorization.ToString();

    var expected = $"Bearer {localKey}";

    if (!CryptographicOperations.FixedTimeEquals(
        Encoding.UTF8.GetBytes(authorization),
        Encoding.UTF8.GetBytes(expected)))
    {
        context.Response.StatusCode =
            StatusCodes.Status401Unauthorized;

        await context.Response.WriteAsJsonAsync(new
        {
            error = new
            {
                message = "Invalid local adapter API key.",
                type = "authentication_error"
            }
        });

        return;
    }

    await next();
});

// Получение списка моделей.
app.MapGet("/v1/models", async (
    HttpContext context,
    IHttpClientFactory factory) =>
{
    await ForwardAsync(
        context,
        factory,
        HttpMethod.Get,
        "models",
        false);
});

// Генерация ответов.
app.MapPost("/v1/chat/completions", async (
    HttpContext context,
    IHttpClientFactory factory) =>
{
    await ForwardAsync(
        context,
        factory,
        HttpMethod.Post,
        "chat/completions",
        true);
});

await app.RunAsync();

async Task ForwardAsync(
    HttpContext context,
    IHttpClientFactory factory,
    HttpMethod method,
    string endpoint,
    bool useSession)
{
    var cancellationToken = context.RequestAborted;

    using var timeout = CancellationTokenSource
        .CreateLinkedTokenSource(cancellationToken);

    timeout.CancelAfter(TimeSpan.FromMinutes(30));

    var token = timeout.Token;

    try
    {
        using var client = factory.CreateClient("OpenCodeGo");

        using var request = new HttpRequestMessage(
            method,
            endpoint);

        if (useSession)
        {
            request.Headers.Add(
                "x-opencode-session",
                sessionId);
        }

        if (method == HttpMethod.Post)
        {
            request.Content = new StreamContent(
                context.Request.Body);

            request.Content.Headers.ContentType =
                new MediaTypeHeaderValue("application/json")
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
                request.Headers.TryAddWithoutValidation(
                    "Accept",
                    accept);
            }
        }

        logger.LogInformation(
            "{Method} /v1/{Endpoint}",
            method,
            endpoint);

        using var response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            token);

        logger.LogInformation(
            "Upstream response: HTTP {StatusCode}",
            (int)response.StatusCode);

        context.Response.StatusCode =
            (int)response.StatusCode;

        context.Response.ContentType =
            response.Content.Headers.ContentType?.ToString()
            ?? "application/json";

        if (response.Headers.RetryAfter is not null)
        {
            context.Response.Headers.RetryAfter =
                response.Headers.RetryAfter.ToString();
        }

        var isStreaming =
            response.Content.Headers.ContentType?.MediaType
            == "text/event-stream";

        if (isStreaming)
        {
            context.Response.Headers.CacheControl = "no-cache";
        }

        await using var source =
            await response.Content.ReadAsStreamAsync(token);

        var buffer = new byte[8192];

        while (true)
        {
            var count = await source.ReadAsync(
                buffer.AsMemory(),
                token);

            if (count == 0)
                break;

            await context.Response.Body.WriteAsync(
                buffer.AsMemory(0, count),
                token);

            if (isStreaming)
            {
                await context.Response.Body.FlushAsync(token);
            }
        }

        await context.Response.Body.FlushAsync(token);

        logger.LogInformation(
            "Request completed: {Endpoint}",
            endpoint);
    }
    catch (OperationCanceledException)
        when (context.RequestAborted.IsCancellationRequested)
    {
        logger.LogInformation("Request cancelled by client");
    }
    catch (OperationCanceledException)
    {
        logger.LogWarning("Upstream request timed out");

        if (!context.Response.HasStarted)
        {
            context.Response.StatusCode = 504;

            await context.Response.WriteAsJsonAsync(new
            {
                error = new
                {
                    message = "OpenCode Go request timed out.",
                    type = "timeout_error"
                }
            });
        }
        else
        {
            context.Abort();
        }
    }
    catch (Exception ex)
    {
        logger.LogError(
            "Upstream request failed: {ExceptionType}",
            ex.GetType().Name);

        if (!context.Response.HasStarted)
        {
            context.Response.StatusCode = 502;

            await context.Response.WriteAsJsonAsync(new
            {
                error = new
                {
                    message = "OpenCode Go connection failed.",
                    type = "upstream_error"
                }
            });
        }
        else
        {
            context.Abort();
        }
    }
}