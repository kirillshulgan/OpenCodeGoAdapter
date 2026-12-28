namespace OpenCodeGoAdapter.Metrics;

public sealed record HistoryFilter(string Profile = "", string Model = "", RequestOutcome? Outcome = null)
{
    internal bool Matches(string? profile, string? model, RequestOutcome? outcome) =>
        (Outcome == null || Outcome == outcome) &&
        (Profile.Length == 0 || profile?.Contains(Profile, StringComparison.OrdinalIgnoreCase) == true) &&
        (Model.Length == 0 || model?.Contains(Model, StringComparison.OrdinalIgnoreCase) == true);
}

public sealed record HistoryPage(long Revision, long ResetNumber, IReadOnlyList<SessionStatistics> Sessions,
    IReadOnlyList<RequestMetricsSnapshot> Requests, bool HasMore, bool SessionExpired = false);

public sealed partial class MetricsCollector
{
    private long _historyRevision;
    private long _resetNumber;
    public long HistoryRevision { get { lock (_sync) return _historyRevision; } }

    // Filter before limiting. Capture the revision and data under the same lock, including
    // the reset generation: a reset and a new completion can leave all counts unchanged.
    public HistoryPage ReadHistory(bool requests, HistoryFilter filter, string? sessionId = null,
        Guid? sessionRecordId = null)
    {
        const int limit = 100;
        long revision, reset;
        RequestMetricsSnapshot[] history;
        lock (_sync)
        {
            revision = _historyRevision;
            reset = _resetNumber;
            if (!requests)
            {
                var rows = new List<SessionStatistics>();
                for (var node = _sessionOrder.Last; node != null; node = node.Previous)
                {
                    var session = _sessions[node.Value];
                    if (!session.Matches(filter)) continue;
                    if (rows.Count == limit) return new(revision, reset, rows, [], true);
                    rows.Add(session.CreateSnapshot());
                }
                return new(revision, reset, rows, [], false);
            }

            if (sessionId != null)
            {
                if (!_sessions.TryGetValue(sessionId, out var selected) ||
                    sessionRecordId != null && selected.RecordId != sessionRecordId)
                    return new(revision, reset, [], [], false, SessionExpired: true);
                sessionRecordId = selected.RecordId;
            }
            history = _history.ToArray();
        }

        var matches = new List<RequestMetricsSnapshot>();
        for (var i = history.Length - 1; i >= 0; i--)
        {
            var item = history[i];
            if (sessionId != null && sessionId != item.SessionId) continue;
            if (filter.Matches(item.Profile, item.Model, item.Outcome))
            {
                if (matches.Count == limit) return new(revision, reset, [], matches, true);
                matches.Add(item);
            }
            // Request history can outlive the session accumulator. Stop even if its first
            // request was filtered out, so reopening the same conversation cannot mix totals.
            if (sessionId != null && item.RequestId == sessionRecordId) break;
        }
        return new(revision, reset, [], matches, false);
    }
}
