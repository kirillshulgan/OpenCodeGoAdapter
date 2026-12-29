using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Configuration.Enum;
using OpenCodeGoAdapter.Localization;

namespace Adapter.Desktop;

public sealed partial class OptionToggle(string label, bool initial, Action<bool> edit) : ObservableObject
{
    public string Label { get; } = label;
    [ObservableProperty] private bool enabled = initial;
    partial void OnEnabledChanged(bool value) => edit(value);
}

public sealed partial class SharedOptionsViewModel : ObservableObject
{
    private readonly LocalizationService _language;
    private SharedSettings _saved = new();
    private MetricsOptions _metrics = new();
    private DiagnosticsOptions _diagnostics = new();
    private string? _notice;
    public string this[string key] => _language[key];
    public string Notice => _notice == null ? "" : this[_notice];
    public bool Dirty => Mode != (int)_saved.LogMode || LogLimit != _saved.MaxLogEntries.ToString() ||
        RequestLimit != _saved.MaxRequestHistory.ToString() || SessionLimit != _saved.MaxSessionHistory.ToString() ||
        _metrics != _saved.Metrics || _diagnostics != _saved.Diagnostics;

    [ObservableProperty] private int mode;
    [ObservableProperty] private string logLimit = "";
    [ObservableProperty] private string requestLimit = "";
    [ObservableProperty] private string sessionLimit = "";
    [ObservableProperty] private OptionToggle[] metrics = [];
    [ObservableProperty] private OptionToggle[] diagnostics = [];
    [ObservableProperty] private bool invalid;
    partial void OnModeChanged(int value) => Edited();
    partial void OnLogLimitChanged(string value) => Edited();
    partial void OnRequestLimitChanged(string value) => Edited();
    partial void OnSessionLimitChanged(string value) => Edited();

    internal SharedOptionsViewModel(LocalizationService language)
    {
        _language = language;
        Cancel();
    }

    private void Edited()
    {
        Invalid = false;
        _notice = Dirty ? "Settings.UnsavedChanges" : null;
        OnPropertyChanged(nameof(Dirty));
        OnPropertyChanged(nameof(Notice));
    }

    internal void Sync(SharedSettings current)
    {
        // Language and routing have separate editors. Neither should discard pending logging edits.
        var reload = (_saved with { Language = current.Language, PrimaryRouteMode = current.PrimaryRouteMode }) != current;
        _saved = current;
        if (reload) Cancel();
    }

    internal void Translate()
    {
        OnPropertyChanged("Item[]");
        OnPropertyChanged(nameof(Notice));
        BuildToggles();
    }

    [RelayCommand]
    private void Cancel()
    {
        Mode = (int)_saved.LogMode;
        LogLimit = _saved.MaxLogEntries.ToString();
        RequestLimit = _saved.MaxRequestHistory.ToString();
        SessionLimit = _saved.MaxSessionHistory.ToString();
        _metrics = _saved.Metrics;
        _diagnostics = _saved.Diagnostics;
        BuildToggles();
        Edited();
    }

    internal void Accept(SharedSettings next)
    {
        _saved = next;
        Cancel();
        _notice = "Settings.Saved";
        OnPropertyChanged(nameof(Notice));
    }

    internal bool TryBuild(SharedSettings current, out SharedSettings next)
    {
        static bool Limit(string text, out int number) =>
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number is >= 10 and <= 10000;
        next = current;
        if (!Dirty) return false;
        if (!Limit(LogLimit, out var logs) || !Limit(RequestLimit, out var requests) ||
            !Limit(SessionLimit, out var sessions) || !Enum.IsDefined((LogModeEnum)Mode))
        {
            Invalid = true;
            _notice = "Desktop.LimitError";
            OnPropertyChanged(nameof(Notice));
            return false;
        }
        next = current with
        {
            LogMode = (LogModeEnum)Mode, MaxLogEntries = logs, MaxRequestHistory = requests,
            MaxSessionHistory = sessions, Metrics = _metrics, Diagnostics = _diagnostics
        };
        return true;
    }

    private void BuildToggles()
    {
        OptionToggle Toggle(string key, bool initial, Action<bool> change) =>
            new(this[key], initial, v => { change(v); Edited(); });
        Metrics =
        [
            Toggle("Metrics.Model", _metrics.Model, v => _metrics = _metrics with { Model = v }),
            Toggle("Metrics.TTFT", _metrics.TTFT, v => _metrics = _metrics with { TTFT = v }),
            Toggle("Metrics.Duration", _metrics.Duration, v => _metrics = _metrics with { Duration = v }),
            Toggle("Metrics.InputTokens", _metrics.InputTokens, v => _metrics = _metrics with { InputTokens = v }),
            Toggle("Metrics.OutputTokens", _metrics.OutputTokens, v => _metrics = _metrics with { OutputTokens = v }),
            Toggle("Metrics.CachedTokens", _metrics.CachedTokens, v => _metrics = _metrics with { CachedTokens = v }),
            Toggle("Metrics.TokensPerSecond", _metrics.TokensPerSecond, v => _metrics = _metrics with { TokensPerSecond = v }),
            Toggle("Metrics.ToolCalls", _metrics.ToolCalls, v => _metrics = _metrics with { ToolCalls = v }),
            Toggle("Metrics.SessionId", _metrics.SessionId, v => _metrics = _metrics with { SessionId = v }),
            Toggle("Metrics.Initiator", _metrics.Initiator, v => _metrics = _metrics with { Initiator = v })
        ];
        Diagnostics =
        [
            Toggle("Diagnostics.ShowModelRequests", _diagnostics.ShowModelRequests, v => _diagnostics = _diagnostics with { ShowModelRequests = v }),
            Toggle("Diagnostics.ShowHealthChecks", _diagnostics.ShowHealthChecks, v => _diagnostics = _diagnostics with { ShowHealthChecks = v }),
            Toggle("Diagnostics.ShowInteractionId", _diagnostics.ShowInteractionId, v => _diagnostics = _diagnostics with { ShowInteractionId = v }),
            Toggle("Diagnostics.ShowFullSessionId", _diagnostics.ShowFullSessionId, v => _diagnostics = _diagnostics with { ShowFullSessionId = v }),
            Toggle("Diagnostics.ShowResponseSize", _diagnostics.ShowResponseSize, v => _diagnostics = _diagnostics with { ShowResponseSize = v }),
            Toggle("Diagnostics.ShowRequestPath", _diagnostics.ShowRequestPath, v => _diagnostics = _diagnostics with { ShowRequestPath = v }),
            Toggle("Diagnostics.ShowResponseHeadersTime", _diagnostics.ShowResponseHeadersTime, v => _diagnostics = _diagnostics with { ShowResponseHeadersTime = v }),
            Toggle("Diagnostics.ShowSessionResolutionMethod", _diagnostics.ShowSessionResolutionMethod, v => _diagnostics = _diagnostics with { ShowSessionResolutionMethod = v })
        ];
    }
}
