using Microsoft.Extensions.Options;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Logging;
using OpenCodeGoAdapter.Metrics;
using OpenCodeGoAdapter.Sessions;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace OpenCodeGoAdapter.Proxy;

/// <summary>
/// Creates and sends requests to the upstream OpenCode Go API.
/// </summary>
public sealed class OpenCodeProxyService
{
    public const string HttpClientName = "OpenCodeGo";
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly OpenCodeAdapterOptions _options;
    private readonly AdapterLogger _logger;
    private readonly CancellationToken _stopping;
    private readonly MetricsCollector _metricsCollector;

    public OpenCodeProxyService(
        IHttpClientFactory httpClientFactory,
        IOptions<OpenCodeAdapterOptions> options,
        AdapterLogger logger,
        MetricsCollector metricsCollector,
        IHostApplicationLifetime lifetime)
    {
        _stopping = lifetime.ApplicationStopping;
        _httpClientFactory = httpClientFactory;
        _options = options.Value;
        _logger = logger;
        _metricsCollector = metricsCollector;
    }

    /// <summary>
    /// Sends the original request without buffering the upstream response.
    /// The caller owns and must dispose the returned response.
    /// </summary>
    private sealed class ReplayContent(HttpRequest source) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            SerializeToStreamAsync(stream, context, source.HttpContext.RequestAborted);

        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context,
            CancellationToken token)
        {
            source.Body.Position = 0;
            return source.Body.CopyToAsync(stream, token);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = source.ContentLength ?? 0;
            return source.ContentLength.HasValue;
        }
    }

    private sealed class Attempt
    {
        public ProviderKey? Key { get; set; }
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpContext context, HttpMethod method, string endpoint, SessionResolutionResult? session,
        Attempt attempt, CancellationToken token)
    {
        var profile = context.Features.Get<AdapterProfile>();
        if (profile is null)
            return await SendOnceAsync(context, method, endpoint, session, null, token);

        HttpResponseMessage? last = null;
        var candidates = profile.Candidates();
        foreach (var key in candidates)
        {
            if (!key.TryBegin(DateTimeOffset.UtcNow)) continue;
            attempt.Key = key;
            last?.Dispose();
            last = await SendOnceAsync(context, method, endpoint, session, key, token);
            var reset = profile.Settings.Quota == QuotaSource.Headers
                ? key.ObserveLimits(last.Headers, session?.Model) : null;
            if (last.StatusCode != System.Net.HttpStatusCode.TooManyRequests)
                return last;

            key.RateLimited(last.Headers.RetryAfter,
                reset is { } delay ? (int)Math.Ceiling(delay.TotalSeconds) : profile.Settings.CooldownSeconds,
                DateTimeOffset.UtcNow);
            key.Finish(true);
            attempt.Key = null;
        }
        var wait = candidates.Min(k => k.Usage().AvailableAt) - DateTimeOffset.UtcNow;
        var limited = last ?? new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests)
        {
            Content = JsonContent.Create(new { error = new { message = "All profile keys are cooling down." } })
        };
        limited.Headers.RetryAfter = new RetryConditionHeaderValue(
            TimeSpan.FromSeconds(Math.Clamp(Math.Ceiling(wait.TotalSeconds), 1, int.MaxValue)));
        return limited;
    }

    private async Task<HttpResponseMessage> SendOnceAsync(
        HttpContext context,
        HttpMethod method,
        string endpoint,
        SessionResolutionResult? session,
        ProviderKey? key,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        using var client =
            _httpClientFactory.CreateClient(HttpClientName);

        using var request = new HttpRequestMessage(
            method,
            endpoint);

        var profile = context.Features.Get<AdapterProfile>();
        if (profile is not null && key is not null)
        {
            request.RequestUri = new Uri(new Uri(profile.Settings.UpstreamBaseUrl), endpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Secret);
        }

        if (session is not null && (profile is null || profile.Settings.Compatibility is ClientMode.Copilot or ClientMode.OpenCode ||
            (profile.Settings.Compatibility == ClientMode.Auto && session.ResolutionMethod != SessionResolutionMethodEnum.Temporary)))
        {
            request.Headers.Add(
                "x-opencode-session",
                session.SessionId);
        }

        if (method == HttpMethod.Post)
        {
            request.Content = key is null
                ? new StreamContent(context.Request.Body)
                : new ReplayContent(context.Request);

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

        return await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
    }

    public async Task ForwardAsync(
        HttpContext context,
        HttpMethod method,
        string endpoint,
        SessionResolutionResult? session)
    {
        var attempt = new Attempt();
        var profile = context.Features.Get<AdapterProfile>();
        int? upstreamStatusCode = null;

        bool isStreaming = false;
        bool isCancelled = false;
        bool isTimedOut = false;
        bool isStreamAborted = false;

        string? errorType = null;

        var cancellationToken = context.RequestAborted;

        using var timeout =
            CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, _stopping);

        timeout.CancelAfter(
            TimeSpan.FromMinutes(
                profile?.Settings.RequestTimeoutMinutes ?? _options.RequestTimeoutMinutes));

        var token = timeout.Token;


        // Detailed metrics are collected only for chat requests.

        RequestMetrics? metrics = session is not null
            ? _metricsCollector.BeginRequest(session, route.Mode)
            : null;


        // Lightweight diagnostics for /v1/models.

        var diagnosticStopwatch = metrics is null
            ? Stopwatch.StartNew()
            : null;

        long diagnosticResponseBytes = 0;
        long? diagnosticHeadersMilliseconds = null;

        try
        {
            using var response = await SendAsync(
                context,
                method,
                endpoint,
                session,
                attempt,
                token);

            upstreamStatusCode = (int)response.StatusCode;

            var mediaType =
                response.Content.Headers.ContentType?.MediaType;

            isStreaming = string.Equals(
                mediaType,
                "text/event-stream",
                StringComparison.OrdinalIgnoreCase);

            metrics?.MarkResponseHeadersReceived(
                isStreaming);

            diagnosticHeadersMilliseconds =
                diagnosticStopwatch?.ElapsedMilliseconds;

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


            // Enable incremental SSE observation only when at least
            // one enabled metric requires inspection of the response.

            SseMetricsObserver? sseObserver = null;

            if (metrics is not null &&
                response.IsSuccessStatusCode &&
                isStreaming &&
                metrics.Options.RequiresResponseInspection)
            {
                sseObserver = new SseMetricsObserver(
                    metrics,
                    _options.MaxSseEventSize,
                    _logger);
            }


            // Enable bounded inspection of non-streaming JSON responses.

            var inspectJson =
                metrics is not null &&
                response.IsSuccessStatusCode &&
                !isStreaming &&
                IsJsonMediaType(mediaType) &&
                (metrics.Options.RequiresUsageInspection ||
                 metrics.Options.ToolCalls);

            var inspectionLimit = _options.MaxJsonInspectionSize;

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


            // Forward response bytes without modifying them.

            await using var source =
                await response.Content.ReadAsStreamAsync(token);

            var buffer = new byte[
                _options.StreamBufferSize];

            while (true)
            {
                var count = await source.ReadAsync(
                    buffer.AsMemory(),
                    token);

                if (count == 0)
                {
                    break;
                }


                // Capture the arrival time before writing to Visual Studio.
                // SSE timestamps therefore do not include downstream writes
                // or the time spent parsing the event.

                var arrivalSeconds = sseObserver is not null
                    ? metrics!.ElapsedSeconds
                    : 0d;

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


                // Observe the original bytes after forwarding them.
                // The observer does not replace or modify the buffer.

                sseObserver?.Append(
                    buffer.AsSpan(0, count),
                    arrivalSeconds);


                // Retain only a bounded temporary copy of JSON.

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


            // Process a possible final SSE event that was not followed
            // by an empty line.

            sseObserver?.Complete(
                metrics!.ElapsedSeconds);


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
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            isCancelled = true;
        }
        catch (IOException)
            when (cancellationToken.IsCancellationRequested)
        {
            isCancelled = true;
        }
        catch (Exception ex) when (_stopping.IsCancellationRequested &&
            ex is OperationCanceledException or IOException or HttpRequestException)
        {
            isCancelled = true;
            if (context.Response.HasStarted)
            {
                isStreamAborted = true;
                context.Abort();
            }
            else
            {
                upstreamStatusCode = StatusCodes.Status503ServiceUnavailable;
                context.Response.StatusCode = upstreamStatusCode.Value;
            }
        }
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

                attempt.Key?.Finish(snapshot.Outcome != RequestOutcome.Success, snapshot.InputTokens, snapshot.OutputTokens);
                _metricsCollector.CompleteRequest(
                    snapshot);

                _logger.Request(
                    snapshot.ToLogData());
            }
            else
            {
                attempt.Key?.Finish(resultStatusCode is null or >= 400 || isCancelled || isStreamAborted);
                diagnosticStopwatch?.Stop();

                _logger.Request(
                    new RequestLogData
                    {
                        Method = method.Method,

                        Endpoint = $"{profile?.Path ?? "/v1"}/{endpoint}",
                        Route = route.Mode,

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
                    out var usage, metrics.Options))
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
            // Metrics inspection must not invalidate an upstream response
            // that has already been forwarded to Visual Studio.

            _logger.Debug(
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
}
