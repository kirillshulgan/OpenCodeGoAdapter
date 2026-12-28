using OpenCodeGoAdapter.Sessions;

namespace OpenCodeGoAdapter.Metrics;

/// <summary>
/// Represents an immutable snapshot of conversation statistics.
/// </summary>
public sealed record SessionStatistics
{
    /// <summary>First retained accumulator request. Changes if an evicted conversation is recreated.</summary>
    public Guid RecordId { get; init; }
    public required string SessionId { get; init; }
    public string? Profile { get; init; }

    public required SessionResolutionMethodEnum ResolutionMethod
    {
        get;
        init;
    }

    public required DateTimeOffset FirstRequestAt { get; init; }

    public required DateTimeOffset LastRequestAt { get; init; }

    public string? LastModel { get; init; }

    public string? LastInitiator { get; init; }

    public int? LastMessageCount { get; init; }

    public int? LastAvailableToolCount { get; init; }

    public int? LastStatusCode { get; init; }

    public RequestOutcome? LastOutcome { get; init; }

    public long TotalRequests { get; init; }

    public long SuccessfulRequests { get; init; }

    public long FailedRequests { get; init; }

    public long CancelledRequests { get; init; }

    public long TimedOutRequests { get; init; }

    public long UserRequests { get; init; }

    public long AgentRequests { get; init; }

    public long OtherRequests { get; init; }

    public long StreamingRequests { get; init; }

    public long? InputTokens { get; init; }

    public long? OutputTokens { get; init; }

    public long? CachedTokens { get; init; }

    public long? ToolCalls { get; init; }

    public long ResponseBytes { get; init; }

    public double TotalDurationSeconds { get; init; }

    public double? AverageDurationSeconds { get; init; }

    public double? AverageTTFTSeconds { get; init; }

    public double? AverageTokensPerSecond { get; init; }

    public double? CacheHitPercentage { get; init; }

    public long? TotalTokens =>
        InputTokens.HasValue && OutputTokens.HasValue
            ? InputTokens.Value + OutputTokens.Value
            : null;

    public TimeSpan ActivityDuration =>
        LastRequestAt - FirstRequestAt;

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
}
