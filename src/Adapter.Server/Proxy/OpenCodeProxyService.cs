using Microsoft.Extensions.Options;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Logging;
using OpenCodeGoAdapter.Metrics;
using OpenCodeGoAdapter.Sessions;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;

namespace OpenCodeGoAdapter.Proxy;

/// <summary>
/// Owns local key selection, retries, deadlines, response streaming and request accounting.
/// </summary>
public sealed class OpenCodeProxyService
{
    public const string HttpClientName = DirectTransport.HttpClientName;
    private readonly IUpstreamTransport _direct;
    private readonly OpenCodeAdapterOptions _options;
    private readonly AdapterLogger _logger;
    private readonly CancellationToken _stopping;
    private readonly MetricsCollector _metricsCollector;

    public OpenCodeProxyService(
        IUpstreamTransport transport,
        IOptions<OpenCodeAdapterOptions> options,
        AdapterLogger logger,
        MetricsCollector metricsCollector,
        IHostApplicationLifetime lifetime)
    {
        _stopping = lifetime.ApplicationStopping;
        _direct = transport;
        _options = options.Value;
        _logger = logger;
        _metricsCollector = metricsCollector;
    }

    internal sealed record RouteSnapshot(HostOperation Operation, RouteMode Mode, AdapterProfile? Profile,
        Uri Target, IUpstreamTransport? Transport);

    internal RouteSnapshot CaptureRoute(HttpContext context, HostOperation operation, RouteMode primaryRoute)
    {
        var profile = context.Features.Get<AdapterProfile>();
        var mode = profile?.Settings.RouteMode ?? primaryRoute;
        var baseUrl = profile?.Settings.UpstreamBaseUrl ?? _options.UpstreamBaseUrl;
        var target = UpstreamTarget.Build(operation, new Uri(baseUrl, UriKind.Absolute));
        var transport = UpstreamRouting.Select(mode, operation, target, _direct, context.RequestServices, context.Response);
        return new(operation, mode, profile, target, transport);
    }

    // Own at most one active slot. A Host failure is an attempt, not a provider-key failure.
    private sealed class Attempt(bool direct)
    {
        private ProviderKey? _key;
        public bool CountAgainstKey { get; set; }
        public TimeSpan? Cooldown { get; set; }

        public bool Begin(ProviderKey key)
        {
            if (!key.TryBegin(DateTimeOffset.UtcNow)) return false;
            _key = key;
            CountAgainstKey = direct;
            return true;
        }

        public void Finish(bool failed, long? input = null, long? output = null)
        {
            var key = _key;
            _key = null;
            key?.Finish(failed && CountAgainstKey, input, output);
        }
    }

    private async Task<AttemptResponse?> SendAsync(UpstreamRequest request, AdapterProfile? profile,
        IUpstreamTransport transport, string? model, Attempt attempt, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (profile is null)
        {
            if (!_options.TryGetPrimaryProviderKey(out var providerKey)) return null;
            return await transport.SendOnceAsync(request, providerKey, token);
        }

        var candidates = profile.Candidates();
        if (candidates.Length == 0 ||
            candidates.Any(key => !CredentialService.IsValidPair(profile.LocalKey, key.Secret)))
            return null;
        HttpResponseMessage? last = null;
        try
        {
            foreach (var key in candidates)
            {
                token.ThrowIfCancellationRequested();
                if (!attempt.Begin(key)) continue;
                last?.Dispose();
                last = null;
                var result = await transport.SendOnceAsync(request, key.Secret, token);
                last = result.Response;
                attempt.CountAgainstKey = result.Source == ResponseSource.Provider;
                if (!attempt.CountAgainstKey) return result;
                var reset = profile.Settings.Quota == QuotaSource.Headers
                    ? key.ObserveLimits(last.Headers, model) : null;
                if (last.StatusCode != System.Net.HttpStatusCode.TooManyRequests) return result;

                key.RateLimited(last.Headers.RetryAfter,
                    reset is { } delay ? (int)Math.Ceiling(delay.TotalSeconds) : profile.Settings.CooldownSeconds,
                    DateTimeOffset.UtcNow);
                attempt.Finish(true);
            }
            var wait = candidates.Min(k => k.Usage().AvailableAt) - DateTimeOffset.UtcNow;
            var retry = TimeSpan.FromSeconds(Math.Clamp(Math.Ceiling(wait.TotalSeconds), 1, int.MaxValue));
            if (last is null)
            {
                attempt.Cooldown = retry;
                return null;
            }
            last.Headers.RetryAfter = new RetryConditionHeaderValue(retry);
            return new AttemptResponse(last, ResponseSource.Provider);
        }
        catch
        {
            last?.Dispose();
            throw;
        }
    }

    private static UpstreamRequest CreateRequest(HttpRequest input, RouteSnapshot route, SessionResolutionResult? session)
    {
        var profile = route.Profile;
        var sendSession = session is not null && (profile is null ||
            profile.Settings.Compatibility is ClientMode.Copilot or ClientMode.OpenCode ||
            (profile.Settings.Compatibility == ClientMode.Auto &&
             session.ResolutionMethod != SessionResolutionMethodEnum.Temporary));
        return new UpstreamRequest
        {
            RouteMode = route.Mode,
            Operation = route.Operation,
            Target = route.Target,
            SessionId = sendSession ? session!.SessionId : null,
            Accept = input.Headers.Accept,
            Body = route.Operation == HostOperation.Chat ? input.Body : null,
            ContentLength = route.Operation == HostOperation.Chat ? input.ContentLength : null
        };
    }

    public Task ForwardAsync(HttpContext context, HostOperation operation, SessionResolutionResult? session,
        RouteMode primaryRoute) => ForwardAsync(context, CaptureRoute(context, operation, primaryRoute), session);

    internal async Task ForwardAsync(HttpContext context, RouteSnapshot route, SessionResolutionResult? session)
    {
        // Keep local diagnostics independent of the provider's base URL.
        var endpoint = UpstreamTarget.RelativePath(route.Operation);
        var attempt = new Attempt(route.Mode == RouteMode.Direct);
        var profile = route.Profile;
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
            if (route.Transport == null)
            {
                upstreamStatusCode = StatusCodes.Status503ServiceUnavailable;
                await WriteProxyErrorAsync(context, upstreamStatusCode.Value,
                    route.Mode == RouteMode.AdapterHost ? "AdapterHost is unavailable." : "Invalid endpoint route.",
                    "route_unavailable");
                return;
            }
            var request = CreateRequest(context.Request, route, session);
            var result = await SendAsync(request, profile, route.Transport, session?.Model, attempt, token);
            if (result is null)
            {
                if (attempt.Cooldown is { } wait)
                {
                    upstreamStatusCode = StatusCodes.Status429TooManyRequests;
                    await WriteProxyErrorAsync(context, upstreamStatusCode.Value,
                        "All profile keys are cooling down.", "rate_limit_error", wait);
                    return;
                }
                upstreamStatusCode = StatusCodes.Status503ServiceUnavailable;
                await WriteProxyErrorAsync(context, upstreamStatusCode.Value,
                    "Provider credentials are unavailable.", "provider_credentials_unavailable");
                return;
            }

            using var response = result.Value.Response;
            token.ThrowIfCancellationRequested();
            if (result.Value.Source != ResponseSource.Provider)
            {
                var status = result.Value.Source == ResponseSource.Host ? (int)response.StatusCode : 0;
                var (code, message, type) = UpstreamRouting.HostError(status);
                upstreamStatusCode = code;
                isTimedOut = code == StatusCodes.Status504GatewayTimeout;
                await WriteProxyErrorAsync(context, code, message, type);
                return;
            }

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
            foreach (var header in response.Headers)
            {
                if (header.Key.StartsWith("x-ratelimit-", StringComparison.OrdinalIgnoreCase) &&
                    HostProtocol.CanCopyResponseHeader(header.Key))
                    context.Response.Headers[header.Key] = header.Value.ToArray();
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

            // A client cancellation or a broken relay after a successful response is not
            // evidence against the key. Preserve a confirmed provider error (e.g. 401).
            if (upstreamStatusCode is not >= 400 &&
                (isCancelled || (isStreamAborted && route.Mode == RouteMode.AdapterHost)))
                attempt.CountAgainstKey = false;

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

                attempt.Finish(snapshot.Outcome != RequestOutcome.Success, snapshot.InputTokens, snapshot.OutputTokens);
                _metricsCollector.CompleteRequest(
                    snapshot);

                _logger.Request(
                    snapshot.ToLogData());
            }
            else
            {
                attempt.Finish(resultStatusCode is null or >= 400 || isCancelled || isStreamAborted);
                diagnosticStopwatch?.Stop();

                _logger.Request(
                    new RequestLogData
                    {
                        Method = context.Request.Method,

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
        string errorType,
        TimeSpan? retryAfter = null)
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
        if (retryAfter.HasValue)
            context.Response.Headers.RetryAfter = new RetryConditionHeaderValue(retryAfter.Value).ToString();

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
