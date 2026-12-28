namespace OpenCodeGoAdapter.Metrics;

public readonly record struct ChartSample(double DurationSeconds, double? TTFTSeconds,
    long? InputTokens, long? OutputTokens);

public sealed record StatisticsFrame(ApplicationStatistics Totals, long Revision,
    IReadOnlyList<ChartSample>? Samples);

/// <summary>
/// Represents an immutable snapshot of application-wide statistics.
/// </summary>
public sealed record ApplicationStatistics
{
    public required DateTimeOffset ApplicationStartedAt
    {
        get;
        init;
    }

    public required DateTimeOffset StatisticsStartedAt
    {
        get;
        init;
    }

    public required DateTimeOffset CapturedAt { get; init; }

    public required TimeSpan Uptime { get; init; }

    public int ActiveRequests { get; init; }

    public int PeakActiveRequests { get; init; }

    public int TrackedSessions { get; init; }

    public int RequestHistoryCount { get; init; }

    public long TotalRequests { get; init; }

    public long SuccessfulRequests { get; init; }

    public long FailedRequests { get; init; }

    public long CancelledRequests { get; init; }

    public long TimedOutRequests { get; init; }

    public long HttpErrors { get; init; }

    public long ConnectionErrors { get; init; }

    public long AbortedStreams { get; init; }

    public long RateLimitedRequests { get; init; }

    public long UserRequests { get; init; }

    public long AgentRequests { get; init; }

    public long OtherRequests { get; init; }

    public long StreamingRequests { get; init; }

    public long ConversationAnchorRequests { get; init; }

    public long InteractionFallbackRequests { get; init; }

    public long TemporarySessionRequests { get; init; }
    public long OpenCodeRequests { get; init; }

    public long? InputTokens { get; init; }

    public long? OutputTokens { get; init; }

    public long? CachedTokens { get; init; }

    public long? ToolCalls { get; init; }

    public long ResponseBytes { get; init; }

    public long RequestsWithUsage { get; init; }

    public long RequestsWithTTFT { get; init; }

    public long RequestsWithSpeed { get; init; }

    public double TotalDurationSeconds { get; init; }

    public double? AverageDurationSeconds { get; init; }

    public double? AverageTTFTSeconds { get; init; }

    public double? AverageTokensPerSecond { get; init; }

    public double? CacheHitPercentage { get; init; }

    public long? TotalTokens =>
        InputTokens.HasValue && OutputTokens.HasValue
            ? InputTokens.Value + OutputTokens.Value
            : null;

    public double? SuccessPercentage
    {
        get
        {
            var completed =
                TotalRequests - CancelledRequests;

            return completed > 0
                ? SuccessfulRequests * 100.0 / completed
                : null;
        }
    }

    public double? ErrorPercentage
    {
        get
        {
            var completed =
                TotalRequests - CancelledRequests;

            return completed > 0
                ? FailedRequests * 100.0 / completed
                : null;
        }
    }

    public double? ConversationAnchorPercentage =>
        TotalRequests > 0
            ? ConversationAnchorRequests * 100.0 /
              TotalRequests
            : null;

    public double ResponseMegabytes =>
        ResponseBytes / 1024.0 / 1024.0;
}
