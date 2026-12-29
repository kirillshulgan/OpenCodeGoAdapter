using System.Diagnostics;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Logging;
using OpenCodeGoAdapter.Sessions;

namespace OpenCodeGoAdapter.Metrics;

/// <summary>
/// Describes the final outcome of an adapter request.
/// </summary>
public enum RequestOutcome
{
    Success = 0,
    HttpError = 1,
    Cancelled = 2,
    Timeout = 3,
    ConnectionError = 4,
    StreamAborted = 5
}

/// <summary>
/// Represents an immutable snapshot of a completed request.
/// </summary>
public sealed record RequestMetricsSnapshot
{
    public required Guid RequestId { get; init; }

    public required DateTimeOffset StartedAt { get; init; }

    public required DateTimeOffset CompletedAt { get; init; }

    public required string SessionId { get; init; }
    public string? Profile { get; init; }
    public string? ApiPath { get; init; }
    // Selected before the first body read. Missing data does not imply a direct send.
    public RouteMode? Route { get; init; }

    public required SessionResolutionMethodEnum ResolutionMethod
    {
        get;
        init;
    }

    public string? InteractionId { get; init; }

    public string? Initiator { get; init; }

    public string? Model { get; init; }

    public int? MessageCount { get; init; }

    public int? AvailableToolCount { get; init; }

    public required RequestOutcome Outcome { get; init; }

    public int? StatusCode { get; init; }

    public string? ErrorType { get; init; }

    public bool IsStreaming { get; init; }

    public bool IsStreamAborted { get; init; }

    public required double DurationSeconds { get; init; }

    public long? ResponseHeadersMilliseconds { get; init; }

    public double? TTFTSeconds { get; init; }

    public double? LastTokenSeconds { get; init; }

    public long? InputTokens { get; init; }

    public long? OutputTokens { get; init; }

    public long? CachedTokens { get; init; }

    public double? TokensPerSecond { get; init; }

    public int? ToolCalls { get; init; }

    public long ResponseBytes { get; init; }

    public bool IsSuccessful =>
        Outcome == RequestOutcome.Success;

    public bool IsCancelled =>
        Outcome == RequestOutcome.Cancelled;

    public bool IsTimedOut =>
        Outcome == RequestOutcome.Timeout;

    public bool IsFailed =>
        !IsSuccessful && !IsCancelled;

    public long? TotalTokens =>
        InputTokens.HasValue && OutputTokens.HasValue
            ? InputTokens.Value + OutputTokens.Value
            : null;

    public double? CacheHitPercentage =>
        InputTokens is > 0 && CachedTokens.HasValue
            ? CachedTokens.Value * 100.0 / InputTokens.Value
            : null;

    /// <summary>
    /// Converts request metrics to the existing logging model.
    /// </summary>
    public RequestLogData ToLogData()
    {
        return new RequestLogData
        {
            SessionId = SessionId,

            InteractionId = InteractionId,

            Initiator = Initiator,

            Model = Model,

            SessionResolutionMethod =
                ResolutionMethod.ToString(),

            Method = "POST",

            Endpoint = (ApiPath ?? "/v1") + "/chat/completions",
            Route = Route,

            StatusCode = StatusCode,

            DurationSeconds = DurationSeconds,

            ResponseHeadersMilliseconds =
                ResponseHeadersMilliseconds,

            TTFTSeconds = TTFTSeconds,

            InputTokens = InputTokens,

            OutputTokens = OutputTokens,

            CachedTokens = CachedTokens,

            TokensPerSecond = TokensPerSecond,

            ToolCalls = ToolCalls,

            ResponseBytes = ResponseBytes,

            IsStreaming = IsStreaming,

            IsCancelled = IsCancelled,

            IsTimedOut = IsTimedOut,

            IsStreamAborted = IsStreamAborted,

            ErrorType = ErrorType
        };
    }
}

/// <summary>
/// Collects measurements for a single chat completion request.
/// Each instance belongs to exactly one request.
/// </summary>
public sealed class RequestMetrics
{
    private readonly Stopwatch _stopwatch;

    private readonly SessionResolutionResult _session;

    private readonly MetricsOptions _options;
    private readonly RouteMode? _route;

    // Very short delivery bursts mostly measure buffering and scheduling jitter.
    private const double MinimumSpeedWindowSeconds = 0.1;

    private double? _firstTokenSeconds;

    private double? _lastTokenSeconds;

    private bool _completed;

    public RequestMetrics(
        SessionResolutionResult session,
        MetricsOptions options,
        RouteMode? route = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(options);

        _session = session;

        _options = options;
        _route = route;

        RequestId = Guid.NewGuid();

        StartedAt = DateTimeOffset.UtcNow;

        _stopwatch = Stopwatch.StartNew();
    }

    public Guid RequestId { get; }

    public DateTimeOffset StartedAt { get; }

    public MetricsOptions Options => _options;

    public string SessionId => _session.SessionId;

    public string? Model => _session.Model;

    public string? Initiator => _session.Initiator;

    public long ElapsedMilliseconds =>
        _stopwatch.ElapsedMilliseconds;

    public double ElapsedSeconds =>
        _stopwatch.Elapsed.TotalSeconds;

    public long? ResponseHeadersMilliseconds
    {
        get;
        private set;
    }

    public bool IsStreaming
    {
        get;
        private set;
    }

    public long ResponseBytes
    {
        get;
        private set;
    }

    public long? InputTokens
    {
        get;
        private set;
    }

    public long? OutputTokens
    {
        get;
        private set;
    }

    public long? CachedTokens
    {
        get;
        private set;
    }

    public int? ToolCalls
    {
        get;
        private set;
    }

    /// <summary>
    /// Records the receipt of HTTP response headers.
    /// </summary>
    public void MarkResponseHeadersReceived(
        bool isStreaming)
    {
        if (_completed)
        {
            return;
        }

        ResponseHeadersMilliseconds ??=
            _stopwatch.ElapsedMilliseconds;

        IsStreaming = isStreaming;
    }

    /// <summary>
    /// Adds successfully forwarded response bytes.
    /// </summary>
    public void AddResponseBytes(int count)
    {
        if (_completed || count <= 0)
        {
            return;
        }

        ResponseBytes += count;
    }

    /// <summary>
    /// Records a non-empty generated text delta.
    /// </summary>
    public void MarkTextDelta()
    {
        MarkTextDelta(_stopwatch.Elapsed.TotalSeconds);
    }

    /// <summary>
    /// Records a text delta using a previously captured
    /// response arrival timestamp.
    /// </summary>
    public void MarkTextDelta(double elapsedSeconds)
    {
        if (_completed ||
            !_options.RequiresTokenTiming ||
            !double.IsFinite(elapsedSeconds) ||
            elapsedSeconds < 0)
        {
            return;
        }

        _firstTokenSeconds ??= elapsedSeconds;

        if (!_lastTokenSeconds.HasValue ||
            elapsedSeconds > _lastTokenSeconds.Value)
        {
            _lastTokenSeconds = elapsedSeconds;
        }
    }

    /// <summary>
    /// Updates cumulative token usage reported by the provider.
    /// </summary>
    public void ApplyUsage(TokenUsage usage)
    {
        if (_completed)
        {
            return;
        }

        if ((_options.InputTokens ||
             _options.CachedTokens) &&
            usage.InputTokens is >= 0)
        {
            InputTokens = usage.InputTokens;
        }

        if ((_options.OutputTokens ||
             _options.TokensPerSecond) &&
            usage.OutputTokens is >= 0)
        {
            OutputTokens = usage.OutputTokens;
        }

        if (_options.CachedTokens &&
            usage.CachedTokens is >= 0)
        {
            CachedTokens = usage.CachedTokens;
        }
    }

    /// <summary>
    /// Updates the total number of distinct tool calls.
    /// </summary>
    public void SetToolCallCount(int count)
    {
        if (_completed ||
            !_options.ToolCalls ||
            count < 0)
        {
            return;
        }

        ToolCalls = count;
    }

    internal void ClearToolCallCount()
    {
        if (!_completed)
            ToolCalls = null;
    }

    /// <summary>
    /// Stops measurements and creates an immutable snapshot.
    /// </summary>
    public RequestMetricsSnapshot Complete(
        int? statusCode,
        bool isCancelled = false,
        bool isTimedOut = false,
        bool isStreamAborted = false,
        string? errorType = null)
    {
        if (_completed)
        {
            throw new InvalidOperationException(
                "Request metrics have already been completed.");
        }

        _completed = true;

        _stopwatch.Stop();

        var outcome = ResolveOutcome(
            statusCode,
            isCancelled,
            isTimedOut,
            isStreamAborted,
            errorType);

        return new RequestMetricsSnapshot
        {
            RequestId = RequestId,

            StartedAt = StartedAt,

            CompletedAt = DateTimeOffset.UtcNow,

            SessionId = _session.SessionId,
            Profile = _session.Profile,
            ApiPath = _session.ApiPath,
            Route = _route,

            ResolutionMethod =
                _session.ResolutionMethod,

            InteractionId = SanitizeMetadata(
                _session.InteractionId),

            Initiator = SanitizeMetadata(
                _session.Initiator),

            Model = _options.Model
                ? SanitizeMetadata(_session.Model)
                : null,

            MessageCount = _session.MessageCount,

            AvailableToolCount =
                _session.AvailableToolCount,

            Outcome = outcome,

            StatusCode = statusCode,

            ErrorType = errorType,

            IsStreaming = IsStreaming,

            IsStreamAborted = isStreamAborted,

            DurationSeconds =
                _stopwatch.Elapsed.TotalSeconds,

            ResponseHeadersMilliseconds =
                ResponseHeadersMilliseconds,

            TTFTSeconds = _options.TTFT
                ? _firstTokenSeconds
                : null,

            LastTokenSeconds =
                _lastTokenSeconds,

            InputTokens = InputTokens,

            OutputTokens = OutputTokens,

            CachedTokens = CachedTokens,

            TokensPerSecond =
                CalculateTokensPerSecond(),

            ToolCalls = ToolCalls,

            ResponseBytes = ResponseBytes
        };
    }

    private double? CalculateTokensPerSecond()
    {
        if (!_options.TokensPerSecond ||
            OutputTokens is not > 1 ||
            !_firstTokenSeconds.HasValue ||
            !_lastTokenSeconds.HasValue)
        {
            return null;
        }

        var generationSeconds =
            _lastTokenSeconds.Value -
            _firstTokenSeconds.Value;

        if (generationSeconds < MinimumSpeedWindowSeconds)
        {
            return null;
        }

        return (OutputTokens.Value - 1) /
               generationSeconds;
    }

    private static RequestOutcome ResolveOutcome(
        int? statusCode,
        bool isCancelled,
        bool isTimedOut,
        bool isStreamAborted,
        string? errorType)
    {
        if (isCancelled)
        {
            return RequestOutcome.Cancelled;
        }

        if (isTimedOut)
        {
            return RequestOutcome.Timeout;
        }

        if (isStreamAborted)
        {
            return RequestOutcome.StreamAborted;
        }

        if (errorType is not null)
        {
            return RequestOutcome.ConnectionError;
        }

        if (statusCode is >= 200 and < 300)
        {
            return RequestOutcome.Success;
        }

        return RequestOutcome.HttpError;
    }

    private static string? SanitizeMetadata(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return RequestLogFormatter.Sanitize(
            value,
            256);
    }
}
