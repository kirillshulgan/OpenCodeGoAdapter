using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.Metrics;
using OpenCodeGoAdapter.Sessions;

namespace Adapter.Desktop;

public sealed record HistoryField(string Label, string Value);
public sealed record HistoryRow(Guid Key, string SessionId, string Title, string Subtitle, string Time,
    string Outcome, bool Failed, IReadOnlyList<HistoryField> Fields);

/// <summary>Only display fields reach WPF. Do not bind request snapshots or interaction headers.</summary>
public sealed partial class HistoryViewModel : ObservableObject
{
    private readonly AdapterServer _server;
    private long _revision = -1;
    private long? _reset;
    private int _generation;
    private bool _reading;
    private bool _more;
    private string? _message;
    private (string Id, Guid Key)? _scope;

    internal HistoryViewModel(AdapterServer server) => _server = server;
    public string this[string key] => _server.Language["Desktop.History" + key];
    private string Format(string key, params object[] args) => _server.Language.Format("Desktop.History" + key, args);
    public bool Sessions => !Requests;
    public bool CanInspect => Sessions && Selected != null;
    public Guid? SelectedKey => Selected?.Key;
    public bool Empty => Rows.Count == 0;
    public bool NoSelection => Selected == null;
    public string Count => Format(_more ? "Limited" : "Count", Rows.Count);
    public string Hint => _scope is { } s ? Format("Scope", ShortId(s.Id)) : this[Requests ? "RequestHint" : "SessionHint"];
    public string Message => _message == null ? "" : this[_message];
    public bool Available => _server.Metrics != null;
    public string Placeholder => this[!Available ? "Unavailable" : _revision < 0 ? "Loading" :
        Profile.Length + Model.Length + Outcome > 0 ? "NoMatch" : "Empty"];

    [ObservableProperty] private string profile = "";
    [ObservableProperty] private string model = "";
    [ObservableProperty] private int outcome;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Sessions)), NotifyPropertyChangedFor(nameof(CanInspect))]
    private bool requests;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Empty))]
    private IReadOnlyList<HistoryRow> rows = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanInspect)), NotifyPropertyChangedFor(nameof(SelectedKey)),
        NotifyPropertyChangedFor(nameof(NoSelection))]
    private HistoryRow? selected;

    partial void OnProfileChanged(string value) => Invalidate();
    partial void OnModelChanged(string value) => Invalidate();
    partial void OnOutcomeChanged(int value) => Invalidate();

    private void Invalidate()
    {
        _generation++;
        _revision = -1;
        _message = null;
        _more = false;
        Selected = null;
        Rows = [];
        UpdateLabels();
    }

    private void UpdateLabels()
    {
        OnPropertyChanged(nameof(Available));
        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(Hint));
        OnPropertyChanged(nameof(Message));
        OnPropertyChanged(nameof(Placeholder));
    }

    internal void Translate()
    {
        _generation++;
        _revision = -1;
        OnPropertyChanged("Item[]");
        UpdateLabels();
    }

    [RelayCommand]
    private void ClearFilters()
    {
        Profile = Model = "";
        Outcome = 0;
    }

    [RelayCommand]
    private void Browse(string mode)
    {
        if (mode == "Session" && !CanInspect) return;
        _scope = mode == "Session" ? (Selected!.SessionId, Selected.Key) : null;
        Requests = mode != "Sessions";
        if (_scope != null) ClearFilters();
        Invalidate();
    }

    internal async Task RefreshAsync()
    {
        var metrics = _server.Metrics;
        if (_reading || metrics == null || metrics.HistoryRevision == _revision) return;
        _reading = true;
        var generation = _generation;
        var requests = Requests;
        var scope = _scope;
        var filter = new HistoryFilter(Profile.Trim(), Model.Trim(), Outcome > 0 ? (RequestOutcome)(Outcome - 1) : null);
        try
        {
            var page = await Task.Run(() => metrics.ReadHistory(requests, filter, scope?.Id, scope?.Key));
            if (generation != _generation) return;
            var reset = _reset.HasValue && _reset != page.ResetNumber;
            _reset = page.ResetNumber;
            if (page.SessionExpired)
            {
                Browse("Sessions");
                _message = reset ? "Cleared" : "Expired";
                UpdateLabels();
                return;
            }
            _revision = page.Revision;
            _more = page.HasMore;
            var key = SelectedKey;
            if (reset) _message = "Cleared";
            var next = requests ? page.Requests.Select(Describe).ToArray() : page.Sessions.Select(Describe).ToArray();
            Rows = next;
            Selected = reset ? null : next.FirstOrDefault(r => r.Key == key);
            if (!reset && key != null && Selected == null) _message = "Expired";
            UpdateLabels();
        }
        finally { _reading = false; }
    }

    internal void Select(HistoryRow row)
    {
        if (!Rows.Contains(row)) return;
        Selected = row;
        _message = null;
        OnPropertyChanged(nameof(Message));
    }

    private static string ShortId(string id) => Guid.TryParse(id, out var value) ? value.ToString("N")[..8] : "–";
    private static string Stamp(DateTimeOffset value) => value.ToLocalTime().ToString("g");
    private static string Number(double? value) => value?.ToString("0.###") ?? "–";
    private static string Text(object? value) => value?.ToString() ?? "–";
    private string Method(SessionResolutionMethodEnum method) => method == SessionResolutionMethodEnum.OpenCode
        ? "OpenCode" : _server.Language["SessionMethod." + method];
    private HistoryField Field(string name, object? value) => new(this[name], Text(value));
    private string Status(RequestOutcome? outcome, int? code) =>
        (outcome == null ? "–" : this[outcome.ToString()!]) + (code == null ? "" : $" · {code}");

    private HistoryRow Describe(SessionStatistics s) => new(s.RecordId, s.SessionId,
        $"{ShortId(s.SessionId)}  ·  {Format("Requests", s.TotalRequests)}",
        $"{Text(s.Profile)}  ·  {Text(s.LastModel)}", s.LastRequestAt.ToLocalTime().ToString("HH:mm:ss"),
        Status(s.LastOutcome, s.LastStatusCode), s.LastOutcome is not (RequestOutcome.Success or null),
        [
            Field("Profile", s.Profile), Field("LastModel", s.LastModel),
            Field("LastOutcome", Status(s.LastOutcome, s.LastStatusCode)),
            Field("First", Stamp(s.FirstRequestAt)), Field("Last", Stamp(s.LastRequestAt)),
            Field("Totals", $"{s.SuccessfulRequests} / {s.FailedRequests} / {s.CancelledRequests}"),
            Field("Streaming", s.StreamingRequests), Field("Average", Number(s.AverageDurationSeconds)),
            Field("Tokens", $"{Text(s.InputTokens)} / {Text(s.OutputTokens)}"), Field("Cached", s.CachedTokens),
            Field("Tools", s.ToolCalls), Field("Method", Method(s.ResolutionMethod))
        ]);

    private string Route(RequestMetricsSnapshot r) =>
        r.Route is { } mode ? _server.Language["Route." + mode] : "–";

    private HistoryRow Describe(RequestMetricsSnapshot r) => new(r.RequestId, r.SessionId,
        Text(r.Model), $"{Route(r)}  ·  {Text(r.Profile)}  ·  {ShortId(r.SessionId)}",
        r.CompletedAt.ToLocalTime().ToString("HH:mm:ss"), Status(r.Outcome, r.StatusCode), !r.IsSuccessful,
        [
            Field("Profile", r.Profile), Field("Route", Route(r)),
            Field("Model", r.Model), Field("Session", ShortId(r.SessionId)),
            Field("Outcome", Status(r.Outcome, r.StatusCode)), Field("Start", Stamp(r.StartedAt)),
            Field("Duration", Number(r.DurationSeconds)), Field("TTFT", Number(r.TTFTSeconds)),
            Field("Speed", Number(r.TokensPerSecond)), Field("Tokens", $"{Text(r.InputTokens)} / {Text(r.OutputTokens)}"),
            Field("Cached", r.CachedTokens), Field("Tools", r.ToolCalls), Field("Bytes", r.ResponseBytes),
            Field("Format", r.IsStreaming ? "SSE" : "JSON"), Field("Method", Method(r.ResolutionMethod))
        ]);
}
