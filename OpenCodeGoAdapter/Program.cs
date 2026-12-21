using Microsoft.Extensions.Options;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Localization;
using OpenCodeGoAdapter.Logging;
using OpenCodeGoAdapter.Metrics;
using OpenCodeGoAdapter.Sessions;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

Console.OutputEncoding = Encoding.UTF8;

const string applicationVersion = "1.1.0";
const string httpClientName = "OpenCodeGo";

var builder = WebApplication.CreateBuilder(args);


// ============================================================
// 1. Application configuration
// ============================================================

builder.Services
    .AddOptions<OpenCodeAdapterOptions>()
    .BindConfiguration(
        OpenCodeAdapterOptions.SectionName)
    .ValidateDataAnnotations()
    .Validate(
        options =>
            OpenCodeAdapterOptions.IsValidListenUrl(
                options.ListenUrl),
        "ListenUrl must be a valid HTTP loopback URL.")
    .Validate(
        options =>
            OpenCodeAdapterOptions.IsValidUpstreamUrl(
                options.UpstreamBaseUrl),
        "UpstreamBaseUrl must be a valid HTTPS URL ending with '/'.")
    .Validate(
        options =>
            options.AdapterKey != "your-local-adapter-key",
        "Replace the example AdapterKey with a real key.")
    .Validate(
        options =>
            options.UpstreamApiKey != "your-opencode-api-key",
        "Replace the example UpstreamApiKey with a real key.")
    .ValidateOnStart();

var initialConfig = builder.Configuration
    .GetSection(OpenCodeAdapterOptions.SectionName)
    .Get<OpenCodeAdapterOptions>()
    ?? new OpenCodeAdapterOptions();

var listenUrl = initialConfig.ListenUrl;

builder.WebHost.UseUrls(listenUrl);


// ============================================================
// 2. ASP.NET Core logging
// ============================================================

builder.Logging.ClearProviders();

builder.Logging.AddSimpleConsole(options =>
{
    options.SingleLine = true;
    options.TimestampFormat = "HH:mm:ss ";
});


// ============================================================
// 3. Application services
// ============================================================

// Localization

builder.Services.AddSingleton<LocalizationService>();


// Console settings

builder.Services.AddSingleton<ConsoleSettingsService>();


// Logging

builder.Services.AddSingleton<LogBuffer>();

builder.Services.AddSingleton<RequestLogFormatter>();

builder.Services.AddSingleton<AdapterLogger>();

builder.Services.AddHostedService<ConsoleLogWriter>();


// Sessions

builder.Services.AddSingleton<SessionResolver>();


// Metrics

builder.Services.AddSingleton<MetricsCollector>();


// ============================================================
// 4. OpenCode Go HTTP client
// ============================================================

builder.Services
    .AddHttpClient(httpClientName, (sp, client) =>
    {
        var options = sp
            .GetRequiredService<
                IOptions<OpenCodeAdapterOptions>>()
            .Value;

        client.BaseAddress = new Uri(
            options.UpstreamBaseUrl);

        client.Timeout = Timeout.InfiniteTimeSpan;

        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue(
                "Bearer",
                options.UpstreamApiKey);

        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            $"OpenCodeGoAdapter/{applicationVersion}");
    })
    .RemoveAllLoggers()
    .ConfigurePrimaryHttpMessageHandler(sp =>
    {
        var options = sp
            .GetRequiredService<
                IOptions<OpenCodeAdapterOptions>>()
            .Value;

        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,

            UseCookies = false,

            ConnectTimeout = TimeSpan.FromSeconds(
                options.ConnectTimeoutSeconds),

            PooledConnectionLifetime = TimeSpan.FromMinutes(
                options.PooledConnectionLifetimeMinutes)
        };
    });


// ============================================================
// 5. Application initialization
// ============================================================

var app = builder.Build();

var adapterOptions = app.Services
    .GetRequiredService<IOptions<OpenCodeAdapterOptions>>()
    .Value;

var localization = app.Services
    .GetRequiredService<LocalizationService>();

var consoleSettingsService = app.Services
    .GetRequiredService<ConsoleSettingsService>();


consoleSettingsService.SettingsChanged += settings =>
{
    localization.SetLanguage(settings.Language);
};


await consoleSettingsService.LoadAsync();


var configuredLanguage =
    consoleSettingsService.Current.Language;

if (!string.Equals(
        localization.CurrentLanguage,
        configuredLanguage,
        StringComparison.OrdinalIgnoreCase)
    && localization.IsLanguageSupported(configuredLanguage))
{
    localization.SetLanguage(configuredLanguage);
}


var adapterLogger = app.Services
    .GetRequiredService<AdapterLogger>();

var metricsCollector = app.Services
    .GetRequiredService<MetricsCollector>();


// ============================================================
// 6. Application lifetime
// ============================================================

app.Lifetime.ApplicationStarted.Register(() =>
{
    var settings = consoleSettingsService.Current;

    adapterLogger.Information(
        "Startup.Application",
        applicationVersion);

    adapterLogger.Information(
        "Startup.Endpoint",
        $"{listenUrl.TrimEnd('/')}/v1");

    adapterLogger.Information(
        "Startup.Provider",
        "OpenCode Go");

    adapterLogger.Information(
        "Startup.Session",
        "Conversation Anchor");

    adapterLogger.Information(
        "Startup.LoggingMode",
        localization[
            $"LogMode.{settings.LogMode}"]);

    adapterLogger.Information(
        "Startup.Language",
        localization.CurrentLanguage.ToUpperInvariant());

    adapterLogger.Information(
        "Application.Started");
});

app.Lifetime.ApplicationStopping.Register(() =>
{
    adapterLogger.Information(
        "Application.Stopping");
});


// ============================================================
// 7. Local client authentication
// ============================================================

app.Use(async (context, next) =>
{
    if (!context.Request.Path.StartsWithSegments("/v1"))
    {
        await next();

        return;
    }

    var authorization =
        context.Request.Headers.Authorization.ToString();

    var expectedAuthorization =
        $"Bearer {adapterOptions.AdapterKey}";

    var isAuthorized =
        CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(authorization),
            Encoding.UTF8.GetBytes(expectedAuthorization));

    if (!isAuthorized)
    {
        adapterLogger.Warning(
            "Authentication.Failed");

        context.Response.StatusCode =
            StatusCodes.Status401Unauthorized;

        await context.Response.WriteAsJsonAsync(
            new
            {
                error = new
                {
                    message = "Invalid local adapter API key.",
                    type = "authentication_error"
                }
            },
            cancellationToken: context.RequestAborted);

        return;
    }

    await next();
});


// ============================================================
// 8. Health check
// ============================================================

app.MapGet(
    "/health",
    () => Results.Ok(new
    {
        status = "ok",
        version = applicationVersion
    }));


// ============================================================
// 9. Available models
// ============================================================

app.MapGet(
    "/v1/models",
    async (
        HttpContext context,
        IHttpClientFactory httpClientFactory) =>
    {
        await ForwardAsync(
            context,
            httpClientFactory,
            HttpMethod.Get,
            "models",
            null);
    });


// ============================================================
// 10. Chat completions
// ============================================================

app.MapPost(
    "/v1/chat/completions",
    async (
        HttpContext context,
        IHttpClientFactory httpClientFactory,
        SessionResolver sessionResolver) =>
    {
        SessionResolutionResult session;

        try
        {
            session = await sessionResolver.ResolveAsync(
                context);
        }
        catch (OperationCanceledException)
            when (context.RequestAborted.IsCancellationRequested)
        {
            adapterLogger.Debug(
                "Request.Cancelled");

            return;
        }
        catch (IOException)
            when (context.RequestAborted.IsCancellationRequested)
        {
            adapterLogger.Debug(
                "Request.Cancelled");

            return;
        }

        await ForwardAsync(
            context,
            httpClientFactory,
            HttpMethod.Post,
            "chat/completions",
            session);
    });


// ============================================================
// 11. Run application
// ============================================================

await app.RunAsync();


// ============================================================
// 12. HTTP request forwarding
// ============================================================

async Task ForwardAsync(
    HttpContext context,
    IHttpClientFactory httpClientFactory,
    HttpMethod method,
    string endpoint,
    SessionResolutionResult? session)
{
    int? upstreamStatusCode = null;

    bool isStreaming = false;

    bool isCancelled = false;

    bool isTimedOut = false;

    bool isStreamAborted = false;

    string? errorType = null;


    // Request cancellation and timeout.

    var cancellationToken = context.RequestAborted;

    using var timeout =
        CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);

    timeout.CancelAfter(
        TimeSpan.FromMinutes(
            adapterOptions.RequestTimeoutMinutes));

    var token = timeout.Token;


    // Collect detailed metrics only for chat requests.

    RequestMetrics? metrics = session is not null
        ? metricsCollector.BeginRequest(session)
        : null;


    // Lightweight diagnostics for non-chat requests.

    var diagnosticStopwatch = metrics is null
        ? Stopwatch.StartNew()
        : null;

    long diagnosticResponseBytes = 0;

    long? diagnosticHeadersMilliseconds = null;


    try
    {
        using var client =
            httpClientFactory.CreateClient(httpClientName);

        using var request = new HttpRequestMessage(
            method,
            endpoint);


        // Attach the resolved conversation identifier.

        if (session is not null)
        {
            request.Headers.Add(
                "x-opencode-session",
                session.SessionId);
        }


        // Forward the original request body.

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


        // Forward the Accept header.

        foreach (var accept in context.Request.Headers.Accept)
        {
            if (!string.IsNullOrWhiteSpace(accept))
            {
                request.Headers.TryAddWithoutValidation(
                    "Accept",
                    accept);
            }
        }


        // Send the upstream request.

        using var response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            token);


        upstreamStatusCode = (int)response.StatusCode;

        var mediaType =
            response.Content.Headers.ContentType?.MediaType;

        isStreaming = string.Equals(
            mediaType,
            "text/event-stream",
            StringComparison.OrdinalIgnoreCase);


        // Capture response header timing.

        metrics?.MarkResponseHeadersReceived(
            isStreaming);

        diagnosticHeadersMilliseconds =
            diagnosticStopwatch?.ElapsedMilliseconds;


        // Forward the response status and headers.

        context.Response.StatusCode =
            upstreamStatusCode.Value;

        context.Response.ContentType =
            response.Content.Headers.ContentType?.ToString()
            ?? "application/json";

        if (response.Headers.RetryAfter is not null)
        {
            context.Response.Headers.RetryAfter =
                response.Headers.RetryAfter.ToString();
        }

        if (isStreaming)
        {
            context.Response.Headers.CacheControl =
                "no-cache";
        }


        // Enable bounded inspection of non-streaming
        // JSON responses only when relevant metrics are enabled.

        var inspectJson =
            metrics is not null &&
            response.IsSuccessStatusCode &&
            !isStreaming &&
            IsJsonMediaType(mediaType) &&
            (metrics.Options.RequiresUsageInspection ||
             metrics.Options.ToolCalls);

        var inspectionLimit =
            adapterOptions.MaxSseEventSize;

        if (response.Content.Headers.ContentLength
            is long responseLength &&
            responseLength > inspectionLimit)
        {
            inspectJson = false;
        }

        using var jsonBuffer = inspectJson
            ? new MemoryStream()
            : null;

        var inspectionLimitExceeded = false;


        // SSE metrics observer will be connected in stage 6.


        // Forward response bytes without modifying them.

        await using var source =
            await response.Content.ReadAsStreamAsync(token);

        var buffer = new byte[
            adapterOptions.StreamBufferSize];

        while (true)
        {
            var count = await source.ReadAsync(
                buffer.AsMemory(),
                token);

            if (count == 0)
            {
                break;
            }

            await context.Response.Body.WriteAsync(
                buffer.AsMemory(0, count),
                token);

            if (metrics is not null)
            {
                metrics.AddResponseBytes(count);
            }
            else
            {
                diagnosticResponseBytes += count;
            }

            if (isStreaming)
            {
                await context.Response.Body.FlushAsync(token);
            }


            // Retain only a bounded temporary copy of JSON.
            // Never include response contents in logs.

            if (jsonBuffer is not null &&
                !inspectionLimitExceeded)
            {
                if (jsonBuffer.Length + count <= inspectionLimit)
                {
                    jsonBuffer.Write(
                        buffer,
                        0,
                        count);
                }
                else
                {
                    inspectionLimitExceeded = true;

                    jsonBuffer.SetLength(0);
                }
            }
        }

        await context.Response.Body.FlushAsync(token);


        // Inspect a complete non-streaming JSON response.

        if (metrics is not null &&
            jsonBuffer is not null &&
            !inspectionLimitExceeded &&
            jsonBuffer.Length > 0)
        {
            InspectJsonResponse(
                jsonBuffer,
                metrics);
        }
    }

    // Client cancellation.

    catch (OperationCanceledException)
        when (cancellationToken.IsCancellationRequested)
    {
        isCancelled = true;
    }

    // Client disconnected during transfer.

    catch (IOException)
        when (cancellationToken.IsCancellationRequested)
    {
        isCancelled = true;
    }

    // Upstream timeout.

    catch (OperationCanceledException)
    {
        isTimedOut = true;

        isStreamAborted = context.Response.HasStarted;

        if (isStreamAborted)
        {
            context.Abort();
        }
        else
        {
            await WriteProxyErrorAsync(
                context,
                StatusCodes.Status504GatewayTimeout,
                "OpenCode Go request timed out.",
                "timeout_error");
        }
    }

    // Proxy or upstream connection failure.

    catch (Exception ex)
    {
        errorType = ex.GetType().Name;

        isStreamAborted = context.Response.HasStarted;

        if (isStreamAborted)
        {
            context.Abort();
        }
        else
        {
            await WriteProxyErrorAsync(
                context,
                StatusCodes.Status502BadGateway,
                "OpenCode Go connection failed.",
                "upstream_error");
        }
    }

    // Finalize measurements and write a single request log entry.

    finally
    {
        int? resultStatusCode = upstreamStatusCode;

        if (!isStreamAborted)
        {
            if (isTimedOut)
            {
                resultStatusCode =
                    StatusCodes.Status504GatewayTimeout;
            }
            else if (errorType is not null &&
                     !isCancelled)
            {
                resultStatusCode =
                    StatusCodes.Status502BadGateway;
            }
        }

        if (metrics is not null)
        {
            var snapshot = metrics.Complete(
                statusCode: resultStatusCode,
                isCancelled: isCancelled,
                isTimedOut: isTimedOut,
                isStreamAborted: isStreamAborted,
                errorType: errorType);

            metricsCollector.CompleteRequest(
                snapshot);

            adapterLogger.Request(
                snapshot.ToLogData());
        }
        else
        {
            diagnosticStopwatch?.Stop();

            adapterLogger.Request(
                new RequestLogData
                {
                    Method = method.Method,

                    Endpoint = $"/v1/{endpoint}",

                    StatusCode = resultStatusCode,

                    DurationSeconds =
                        diagnosticStopwatch?.Elapsed.TotalSeconds,

                    ResponseHeadersMilliseconds =
                        diagnosticHeadersMilliseconds,

                    ResponseBytes =
                        diagnosticResponseBytes,

                    IsStreaming = isStreaming,

                    IsCancelled = isCancelled,

                    IsTimedOut = isTimedOut,

                    IsStreamAborted = isStreamAborted,

                    ErrorType = errorType
                });
        }
    }
}


// ============================================================
// 13. Non-streaming response inspection
// ============================================================

void InspectJsonResponse(
    MemoryStream buffer,
    RequestMetrics metrics)
{
    if (!buffer.TryGetBuffer(out var segment) ||
        segment.Array is null)
    {
        return;
    }

    var json = new ReadOnlyMemory<byte>(
        segment.Array,
        segment.Offset,
        segment.Count);

    try
    {
        using var document =
            JsonDocument.Parse(json);

        var root = document.RootElement;

        if (metrics.Options.RequiresUsageInspection &&
            UsageParser.TryParse(
                root,
                out var usage))
        {
            metrics.ApplyUsage(usage);
        }

        if (metrics.Options.ToolCalls &&
            UsageParser.TryGetToolCallCount(
                root,
                out var toolCalls))
        {
            metrics.SetToolCallCount(toolCalls);
        }
    }
    catch (JsonException)
    {
        // Response inspection must not invalidate
        // an already forwarded upstream response.

        adapterLogger.Debug(
            "Response.MetricsFailed",
            nameof(JsonException));
    }
}


// ============================================================
// 14. JSON content type detection
// ============================================================

static bool IsJsonMediaType(
    string? mediaType)
{
    if (string.IsNullOrWhiteSpace(mediaType))
    {
        return true;
    }

    return string.Equals(
               mediaType,
               "application/json",
               StringComparison.OrdinalIgnoreCase)
           || mediaType.EndsWith(
               "+json",
               StringComparison.OrdinalIgnoreCase);
}


// ============================================================
// 15. Proxy error responses
// ============================================================

static async Task WriteProxyErrorAsync(
    HttpContext context,
    int statusCode,
    string message,
    string errorType)
{
    if (context.Response.HasStarted)
    {
        context.Abort();

        return;
    }

    if (context.RequestAborted.IsCancellationRequested)
    {
        return;
    }

    context.Response.Clear();

    context.Response.StatusCode = statusCode;

    try
    {
        await context.Response.WriteAsJsonAsync(
            new
            {
                error = new
                {
                    message,
                    type = errorType
                }
            },
            cancellationToken: context.RequestAborted);
    }
    catch (OperationCanceledException)
        when (context.RequestAborted.IsCancellationRequested)
    {
        // The client disconnected while receiving the error.
    }
    catch (IOException)
        when (context.RequestAborted.IsCancellationRequested)
    {
        // The client connection was closed.
    }
}