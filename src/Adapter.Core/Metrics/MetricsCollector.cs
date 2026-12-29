using System.Diagnostics;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Sessions;

namespace OpenCodeGoAdapter.Metrics;

/// <summary>
/// Collects bounded request history, conversation statistics
/// and application-wide metrics.
/// </summary>
public sealed partial class MetricsCollector : IDisposable
{
    private readonly object _sync = new();

    private readonly ConsoleSettingsService _settingsService;

    private readonly Stopwatch _uptime =
        Stopwatch.StartNew();

    private readonly DateTimeOffset _applicationStartedAt =
        DateTimeOffset.UtcNow;

    private readonly LinkedList<RequestMetricsSnapshot> _history =
        new();

    private readonly Dictionary<string, SessionAccumulator>
        _sessions = new(StringComparer.Ordinal);

    private readonly LinkedList<string> _sessionOrder =
        new();

    private readonly HashSet<Guid> _activeRequests =
        new();

    private StatisticsAccumulator _statistics = new();

    private DateTimeOffset _statisticsStartedAt =
        DateTimeOffset.UtcNow;

    private int _peakActiveRequests;

    private int _maxRequestHistory;

    private int _maxSessionHistory;

    private bool _disposed;

    public MetricsCollector(
        ConsoleSettingsService settingsService)
    {
        _settingsService = settingsService;

        var settings = settingsService.Current;

        _maxRequestHistory = Math.Max(
            1,
            settings.MaxRequestHistory);

        _maxSessionHistory = Math.Max(
            1,
            settings.MaxSessionHistory);

        _settingsService.SettingsChanged +=
            OnSettingsChanged;
    }

    /// <summary>
    /// Gets the number of currently active chat requests.
    /// </summary>
    public int ActiveRequestCount
    {
        get
        {
            lock (_sync)
            {
                return _activeRequests.Count;
            }
        }
    }

    /// <summary>
    /// Gets the number of retained conversation records.
    /// </summary>
    public int SessionCount
    {
        get
        {
            lock (_sync)
            {
                return _sessions.Count;
            }
        }
    }

    /// <summary>
    /// Gets the number of retained request records.
    /// </summary>
    public int HistoryCount
    {
        get
        {
            lock (_sync)
            {
                return _history.Count;
            }
        }
    }

    /// <summary>
    /// Starts collecting measurements for a chat request.
    /// </summary>
    public RequestMetrics BeginRequest(
        SessionResolutionResult session, RouteMode? route = null)
    {
        ArgumentNullException.ThrowIfNull(session);

        var settings = _settingsService.Current;

        var metrics = new RequestMetrics(
            settings.Diagnostics.ShowInteractionId ? session : session with { InteractionId = null },
            session.Profile == null ? settings.Metrics :
                settings.Metrics with { InputTokens = true, OutputTokens = true }, route);

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(
                _disposed,
                this);

            _activeRequests.Add(metrics.RequestId);

            _peakActiveRequests = Math.Max(
                _peakActiveRequests,
                _activeRequests.Count);
        }

        return metrics;
    }

    /// <summary>
    /// Registers the immutable result of a completed request.
    /// Duplicate completion notifications are ignored.
    /// </summary>
    public bool CompleteRequest(
        RequestMetricsSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        lock (_sync)
        {
            if (!_activeRequests.Remove(snapshot.RequestId))
            {
                return false;
            }

            if (_disposed)
            {
                return false;
            }

            _statistics.Add(snapshot);

            AddToHistory(snapshot);

            UpdateSession(snapshot);
            _historyRevision++;

            return true;
        }
    }

    /// <summary>
    /// Returns an immutable application statistics snapshot.
    /// </summary>
    public ApplicationStatistics GetStatistics()
    {
        lock (_sync)
        {
            var stats = _statistics;

            return new ApplicationStatistics
            {
                ApplicationStartedAt =
                    _applicationStartedAt,

                StatisticsStartedAt =
                    _statisticsStartedAt,

                CapturedAt =
                    DateTimeOffset.UtcNow,

                Uptime =
                    _uptime.Elapsed,

                ActiveRequests =
                    _activeRequests.Count,

                PeakActiveRequests =
                    _peakActiveRequests,

                TrackedSessions =
                    _sessions.Count,

                RequestHistoryCount =
                    _history.Count,

                TotalRequests =
                    stats.TotalRequests,

                SuccessfulRequests =
                    stats.SuccessfulRequests,

                FailedRequests =
                    stats.FailedRequests,

                CancelledRequests =
                    stats.CancelledRequests,

                TimedOutRequests =
                    stats.TimedOutRequests,

                HttpErrors =
                    stats.HttpErrors,

                ConnectionErrors =
                    stats.ConnectionErrors,

                AbortedStreams =
                    stats.AbortedStreams,

                RateLimitedRequests =
                    stats.RateLimitedRequests,

                UserRequests =
                    stats.UserRequests,

                AgentRequests =
                    stats.AgentRequests,

                OtherRequests =
                    stats.OtherRequests,

                StreamingRequests =
                    stats.StreamingRequests,

                ConversationAnchorRequests =
                    stats.ConversationAnchorRequests,

                InteractionFallbackRequests =
                    stats.InteractionFallbackRequests,

                TemporarySessionRequests =
                    stats.TemporarySessionRequests,
                OpenCodeRequests = stats.OpenCodeRequests,

                InputTokens =
                    stats.InputTokens,

                OutputTokens =
                    stats.OutputTokens,

                CachedTokens =
                    stats.CachedTokens,

                ToolCalls =
                    stats.ToolCalls,

                ResponseBytes =
                    stats.ResponseBytes,

                RequestsWithUsage =
                    stats.RequestsWithUsage,

                RequestsWithTTFT =
                    stats.RequestsWithTTFT,

                RequestsWithSpeed =
                    stats.RequestsWithSpeed,

                TotalDurationSeconds =
                    stats.TotalDurationSeconds,

                AverageDurationSeconds =
                    stats.AverageDurationSeconds,

                AverageTTFTSeconds =
                    stats.AverageTTFTSeconds,

                AverageTokensPerSecond =
                    stats.AverageTokensPerSecond,

                CacheHitPercentage =
                    stats.CacheHitPercentage
            };
        }
    }

    /// <summary>
    /// Returns recent completed requests, newest first.
    /// </summary>
    public IReadOnlyList<RequestMetricsSnapshot>
        GetRecentRequests(int count = 20)
    {
        if (count <= 0)
        {
            return Array.Empty<RequestMetricsSnapshot>();
        }

        lock (_sync)
        {
            var result = new RequestMetricsSnapshot[Math.Min(count, _history.Count)];
            var node = _history.Last;
            for (var i = 0; i < result.Length; i++)
            {
                result[i] = node!.Value;
                node = node.Previous;
            }
            return result;
        }
    }

    /// <summary>
    /// Captures totals and a matching tail in completion order. An unchanged revision
    /// still refreshes active requests and uptime, but does not allocate new samples.
    /// </summary>
    public StatisticsFrame ReadStatistics(long knownRevision = -1)
    {
        lock (_sync)
        {
            ChartSample[]? samples = null;
            if (knownRevision != _historyRevision)
            {
                samples = new ChartSample[Math.Min(20, _history.Count)];
                var node = _history.Last;
                for (var i = samples.Length - 1; i >= 0; i--)
                {
                    var r = node!.Value;
                    samples[i] = new(r.DurationSeconds, r.TTFTSeconds, r.InputTokens, r.OutputTokens);
                    node = node.Previous;
                }
            }
            return new(GetStatistics(), _historyRevision, samples);
        }
    }

    /// <summary>
    /// Returns recently updated conversation statistics.
    /// </summary>
    public IReadOnlyList<SessionStatistics> GetSessions(
        int count = 100)
    {
        if (count <= 0)
        {
            return Array.Empty<SessionStatistics>();
        }

        lock (_sync)
        {
            var result = new List<SessionStatistics>(
                Math.Min(count, _sessions.Count));

            var node = _sessionOrder.Last;

            while (node is not null &&
                   result.Count < count)
            {
                if (_sessions.TryGetValue(
                        node.Value,
                        out var session))
                {
                    result.Add(
                        session.CreateSnapshot());
                }

                node = node.Previous;
            }

            return result;
        }
    }

    /// <summary>
    /// Returns statistics for a specific conversation.
    /// </summary>
    public SessionStatistics? GetSession(
        string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        lock (_sync)
        {
            return _sessions.TryGetValue(
                sessionId,
                out var session)
                    ? session.CreateSnapshot()
                    : null;
        }
    }

    /// <summary>
    /// Returns retained requests for a specific conversation.
    /// </summary>
    public IReadOnlyList<RequestMetricsSnapshot>
        GetSessionRequests(
            string sessionId,
            int count = 50)
    {
        if (string.IsNullOrWhiteSpace(sessionId) ||
            count <= 0)
        {
            return Array.Empty<RequestMetricsSnapshot>();
        }

        RequestMetricsSnapshot[] snapshot;

        lock (_sync)
        {
            snapshot = _history.ToArray();
        }

        return snapshot
            .Reverse()
            .Where(request =>
                string.Equals(
                    request.SessionId,
                    sessionId,
                    StringComparison.Ordinal))
            .Take(count)
            .ToArray();
    }

    /// <summary>
    /// Clears retained request history without resetting
    /// application or conversation statistics.
    /// </summary>
    public void ClearRequestHistory()
    {
        lock (_sync)
        {
            _history.Clear();
            _historyRevision++;
        }
    }

    /// <summary>
    /// Clears retained conversation statistics without
    /// affecting active requests or application totals.
    /// </summary>
    public void ClearSessions()
    {
        lock (_sync)
        {
            _sessions.Clear();

            _sessionOrder.Clear();
            _historyRevision++;
        }
    }

    /// <summary>
    /// Resets completed-request statistics and retained history.
    /// Currently active requests remain registered.
    /// </summary>
    public void ResetStatistics()
    {
        lock (_sync)
        {
            _statistics = new StatisticsAccumulator();
            _historyRevision++;
            _resetNumber++;

            _statisticsStartedAt =
                DateTimeOffset.UtcNow;

            _history.Clear();

            _sessions.Clear();

            _sessionOrder.Clear();

            _peakActiveRequests =
                _activeRequests.Count;
        }
    }

    public void Dispose()
    {
        _settingsService.SettingsChanged -=
            OnSettingsChanged;

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            _uptime.Stop();

            _history.Clear();

            _sessions.Clear();

            _sessionOrder.Clear();

            _activeRequests.Clear();
        }
    }

    private void OnSettingsChanged(
        ConsoleSettings settings)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _maxRequestHistory = Math.Max(
                1,
                settings.MaxRequestHistory);

            _maxSessionHistory = Math.Max(
                1,
                settings.MaxSessionHistory);

            TrimRequestHistory();

            TrimSessions();
            _historyRevision++;
        }
    }

    private void AddToHistory(
        RequestMetricsSnapshot snapshot)
    {
        _history.AddLast(snapshot);

        TrimRequestHistory();
    }

    private void TrimRequestHistory()
    {
        while (_history.Count > _maxRequestHistory)
        {
            _history.RemoveFirst();
        }
    }

    private void UpdateSession(
        RequestMetricsSnapshot snapshot)
    {
        if (!_sessions.TryGetValue(
                snapshot.SessionId,
                out var session))
        {
            var orderNode =
                _sessionOrder.AddLast(
                    snapshot.SessionId);

            session = new SessionAccumulator(
                snapshot,
                orderNode);

            _sessions.Add(
                snapshot.SessionId,
                session);
        }
        else
        {
            _sessionOrder.Remove(
                session.OrderNode);

            _sessionOrder.AddLast(
                session.OrderNode);
        }

        session.Add(snapshot);

        TrimSessions();
    }

    private void TrimSessions()
    {
        while (_sessions.Count > _maxSessionHistory)
        {
            var oldest = _sessionOrder.First;

            if (oldest is null)
            {
                break;
            }

            _sessions.Remove(oldest.Value);

            _sessionOrder.RemoveFirst();
        }
    }

    // ========================================================
    // Internal conversation accumulator
    // ========================================================

    private sealed class SessionAccumulator
    {
        private readonly StatisticsAccumulator _statistics =
            new();

        private DateTimeOffset _firstRequestAt;

        private DateTimeOffset _lastRequestAt;

        private string? _lastModel;

        private string? _lastInitiator;

        private int? _lastMessageCount;

        private int? _lastAvailableToolCount;

        private int? _lastStatusCode;

        private RequestOutcome? _lastOutcome;

        public SessionAccumulator(
            RequestMetricsSnapshot request,
            LinkedListNode<string> orderNode)
        {
            SessionId = request.SessionId;
            RecordId = request.RequestId;
            Profile = request.Profile;

            ResolutionMethod =
                request.ResolutionMethod;

            OrderNode = orderNode;

            _firstRequestAt =
                request.StartedAt;

            _lastRequestAt =
                request.CompletedAt;
        }

        public string SessionId { get; }
        public Guid RecordId { get; }
        public bool Matches(HistoryFilter filter) => filter.Matches(Profile, _lastModel, _lastOutcome);
        public string? Profile { get; }

        public SessionResolutionMethodEnum ResolutionMethod
        {
            get;
        }

        public LinkedListNode<string> OrderNode { get; }

        public void Add(
            RequestMetricsSnapshot request)
        {
            _statistics.Add(request);

            if (request.StartedAt < _firstRequestAt)
            {
                _firstRequestAt =
                    request.StartedAt;
            }

            if (request.CompletedAt >= _lastRequestAt)
            {
                _lastRequestAt =
                    request.CompletedAt;

                _lastModel =
                    request.Model;

                _lastInitiator =
                    request.Initiator;

                _lastMessageCount =
                    request.MessageCount;

                _lastAvailableToolCount =
                    request.AvailableToolCount;

                _lastStatusCode =
                    request.StatusCode;

                _lastOutcome =
                    request.Outcome;
            }
        }

        public SessionStatistics CreateSnapshot()
        {
            return new SessionStatistics
            {
                RecordId = RecordId,
                SessionId = SessionId,
                Profile = Profile,

                ResolutionMethod = ResolutionMethod,

                FirstRequestAt = _firstRequestAt,

                LastRequestAt = _lastRequestAt,

                LastModel = _lastModel,

                LastInitiator = _lastInitiator,

                LastMessageCount = _lastMessageCount,

                LastAvailableToolCount =
                    _lastAvailableToolCount,

                LastStatusCode = _lastStatusCode,

                LastOutcome = _lastOutcome,

                TotalRequests =
                    _statistics.TotalRequests,

                SuccessfulRequests =
                    _statistics.SuccessfulRequests,

                FailedRequests =
                    _statistics.FailedRequests,

                CancelledRequests =
                    _statistics.CancelledRequests,

                TimedOutRequests =
                    _statistics.TimedOutRequests,

                UserRequests =
                    _statistics.UserRequests,

                AgentRequests =
                    _statistics.AgentRequests,

                OtherRequests =
                    _statistics.OtherRequests,

                StreamingRequests =
                    _statistics.StreamingRequests,

                InputTokens =
                    _statistics.InputTokens,

                OutputTokens =
                    _statistics.OutputTokens,

                CachedTokens =
                    _statistics.CachedTokens,

                ToolCalls =
                    _statistics.ToolCalls,

                ResponseBytes =
                    _statistics.ResponseBytes,

                TotalDurationSeconds =
                    _statistics.TotalDurationSeconds,

                AverageDurationSeconds =
                    _statistics.AverageDurationSeconds,

                AverageTTFTSeconds =
                    _statistics.AverageTTFTSeconds,

                AverageTokensPerSecond =
                    _statistics.AverageTokensPerSecond,

                CacheHitPercentage =
                    _statistics.CacheHitPercentage
            };
        }
    }

    // ========================================================
    // Shared numeric statistics accumulator
    // ========================================================

    private sealed class StatisticsAccumulator
    {
        private double _totalTTFTSeconds;

        private double _totalTokensPerSecond;

        private long _inputTokensForCache;

        private long _cachedTokensForCache;

        public long TotalRequests { get; private set; }

        public long SuccessfulRequests { get; private set; }

        public long FailedRequests { get; private set; }

        public long CancelledRequests { get; private set; }

        public long TimedOutRequests { get; private set; }

        public long HttpErrors { get; private set; }

        public long ConnectionErrors { get; private set; }

        public long AbortedStreams { get; private set; }

        public long RateLimitedRequests { get; private set; }

        public long UserRequests { get; private set; }

        public long AgentRequests { get; private set; }

        public long OtherRequests { get; private set; }

        public long StreamingRequests { get; private set; }

        public long ConversationAnchorRequests
        {
            get;
            private set;
        }

        public long InteractionFallbackRequests
        {
            get;
            private set;
        }

        public long OpenCodeRequests { get; private set; }
        public long TemporarySessionRequests
        {
            get;
            private set;
        }

        public long? InputTokens { get; private set; }

        public long? OutputTokens { get; private set; }

        public long? CachedTokens { get; private set; }

        public long? ToolCalls { get; private set; }

        public long ResponseBytes { get; private set; }

        public long RequestsWithUsage { get; private set; }

        public long RequestsWithTTFT { get; private set; }

        public long RequestsWithSpeed { get; private set; }

        public double TotalDurationSeconds
        {
            get;
            private set;
        }

        public double? AverageDurationSeconds =>
            TotalRequests > 0
                ? TotalDurationSeconds / TotalRequests
                : null;

        public double? AverageTTFTSeconds =>
            RequestsWithTTFT > 0
                ? _totalTTFTSeconds / RequestsWithTTFT
                : null;

        public double? AverageTokensPerSecond =>
            RequestsWithSpeed > 0
                ? _totalTokensPerSecond / RequestsWithSpeed
                : null;

        public double? CacheHitPercentage =>
            _inputTokensForCache > 0
                ? _cachedTokensForCache * 100.0 /
                  _inputTokensForCache
                : null;

        public void Add(
            RequestMetricsSnapshot request)
        {
            TotalRequests++;

            TotalDurationSeconds +=
                request.DurationSeconds;

            ResponseBytes += request.ResponseBytes;

            AddOutcome(request);

            AddInitiator(request);

            AddResolutionMethod(request);

            AddUsage(request);

            AddPerformance(request);

            if (request.IsStreaming)
            {
                StreamingRequests++;
            }

            if (request.StatusCode ==
                (int)System.Net.HttpStatusCode.TooManyRequests)
            {
                RateLimitedRequests++;
            }

            if (request.IsStreamAborted)
            {
                AbortedStreams++;
            }

            if (request.ToolCalls.HasValue)
            {
                ToolCalls =
                    (ToolCalls ?? 0L) +
                    request.ToolCalls.Value;
            }
        }

        private void AddOutcome(
            RequestMetricsSnapshot request)
        {
            if (request.IsSuccessful)
            {
                SuccessfulRequests++;
            }
            else if (request.IsCancelled)
            {
                CancelledRequests++;
            }
            else
            {
                FailedRequests++;
            }

            switch (request.Outcome)
            {
                case RequestOutcome.Timeout:
                    TimedOutRequests++;
                    break;

                case RequestOutcome.HttpError:
                    HttpErrors++;
                    break;

                case RequestOutcome.ConnectionError:
                    ConnectionErrors++;
                    break;
            }
        }

        private void AddInitiator(
            RequestMetricsSnapshot request)
        {
            if (string.Equals(
                    request.Initiator,
                    "user",
                    StringComparison.OrdinalIgnoreCase))
            {
                UserRequests++;
            }
            else if (string.Equals(
                         request.Initiator,
                         "agent",
                         StringComparison.OrdinalIgnoreCase))
            {
                AgentRequests++;
            }
            else
            {
                OtherRequests++;
            }
        }

        private void AddResolutionMethod(
            RequestMetricsSnapshot request)
        {
            switch (request.ResolutionMethod)
            {
                case SessionResolutionMethodEnum.ConversationAnchor:
                    ConversationAnchorRequests++;
                    break;

                case SessionResolutionMethodEnum.InteractionFallback:
                    InteractionFallbackRequests++;
                    break;

                case SessionResolutionMethodEnum.OpenCode:
                    OpenCodeRequests++;
                    break;
                case SessionResolutionMethodEnum.Temporary:
                    TemporarySessionRequests++;
                    break;
            }
        }

        private void AddUsage(
            RequestMetricsSnapshot request)
        {
            if (request.InputTokens.HasValue ||
                request.OutputTokens.HasValue ||
                request.CachedTokens.HasValue)
            {
                RequestsWithUsage++;
            }

            if (request.InputTokens.HasValue)
            {
                InputTokens =
                    (InputTokens ?? 0L) +
                    request.InputTokens.Value;
            }

            if (request.OutputTokens.HasValue)
            {
                OutputTokens =
                    (OutputTokens ?? 0L) +
                    request.OutputTokens.Value;
            }

            if (request.CachedTokens.HasValue)
            {
                CachedTokens =
                    (CachedTokens ?? 0L) +
                    request.CachedTokens.Value;
            }

            if (request.InputTokens is > 0 &&
                request.CachedTokens.HasValue &&
                request.CachedTokens.Value <=
                    request.InputTokens.Value)
            {
                _inputTokensForCache +=
                    request.InputTokens.Value;

                _cachedTokensForCache +=
                    request.CachedTokens.Value;
            }
        }

        private void AddPerformance(
            RequestMetricsSnapshot request)
        {
            if (request.TTFTSeconds.HasValue)
            {
                RequestsWithTTFT++;

                _totalTTFTSeconds +=
                    request.TTFTSeconds.Value;
            }

            if (request.TokensPerSecond.HasValue)
            {
                RequestsWithSpeed++;

                _totalTokensPerSecond +=
                    request.TokensPerSecond.Value;
            }
        }
    }
}
