using System.IO;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LiveChartsCore;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using Microsoft.Extensions.DependencyInjection;
using OpenCodeGoAdapter;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.Logging;
using SkiaSharp;

namespace Adapter.Desktop;

public sealed record ActivityItem(string Time, string Message);

public sealed partial class DesktopViewModel : ObservableObject, IDisposable
{
    private readonly AdapterServer _server;
    private readonly DesktopPreferences _preferences;
    private readonly DispatcherTimer _timer;
    private readonly CancellationTokenSource _closing = new();
    private readonly RequestLogFormatter _formatter;
    private readonly ColumnSeries<double> _bars = new()
    {
        Values = Array.Empty<double>(),
        Fill = new SolidColorPaint(new SKColor(0, 130, 120))
    };
    private int _historyCount = -1;
    private long _logRevision = -1;
    private ConsoleSettings? _lastSettings;
    private ServerSnapshot? _snapshot;
    private string? _language;
    private Task? _pending;
    private bool _closed;

    public DesktopViewModel(AdapterServer server, DesktopPreferences preferences, ApplicationPaths paths,
        Dispatcher dispatcher)
    {
        _server = server;
        History = new HistoryViewModel(server);
        Statistics = new StatisticsViewModel(server);
        Journal = new JournalViewModel(server);
        Options = new SharedOptionsViewModel(server.Language);
        _profiles = new ProfileManager(paths, new ProfileStore(paths), []);
        _preferences = preferences;
        _formatter = new RequestLogFormatter(server.Language);
        Series = [_bars];
        _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
            { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += Tick;
    }

    public string Title => $"OpenCode Go Adapter  ·  v{AdapterVersion.Value}";
    public string Version => AdapterVersion.Value;
    public string DirectoryPath => _preferences.DirectoryPath;
    public string this[string key] => _server.Language["Desktop." + key];
    public string Status => this[_server.Snapshot.State.ToString()];
    public bool Running => _server.Snapshot.State == ServerState.Running;
    public bool English => _server.Language.CurrentLanguage == "en";
    public bool Dark => _preferences.Dark;
    public bool CanChangeTheme => !_preferences.Invalid && !Busy;
    public bool CanChangeLanguage => !Busy && _server.Settings != null &&
        _server.Snapshot.ErrorKey != "Server.SettingsFailed";
    public HistoryViewModel History { get; }
    public StatisticsViewModel Statistics { get; }
    public JournalViewModel Journal { get; }
    public SharedOptionsViewModel Options { get; }
    public string PageTitle => this[((DesktopPage)Page) switch
    {
        DesktopPage.Profiles => "Profiles", DesktopPage.Activity => "Activity", DesktopPage.Settings => "Settings",
        DesktopPage.History => "HistoryTitle", DesktopPage.Statistics => "Statistics", _ => "Overview"
    }];
    public ISeries[] Series { get; }
    public Axis[] XAxes { get; } = [new Axis { IsVisible = false }];
    public Axis[] YAxes { get; } = [new Axis
    {
        MinLimit = 0, TextSize = 11, ForceStepToMin = true, MinStep = 1,
        LabelsPaint = new SolidColorPaint(SKColors.Gray),
        SeparatorsPaint = new SolidColorPaint(new SKColor(125, 146, 162, 65)) { StrokeThickness = 1 }
    }];
    public IEnumerable<ActivityItem> Recent => Events.Take(4);
    public bool NoEvents => Events.Count == 0;
    public bool NoAddresses => Addresses.Count == 0;
    public bool NoQuota => Limits.Count == 0;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(PageTitle))] private int page;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanChangeTheme)), NotifyPropertyChangedFor(nameof(CanChangeLanguage)),
        NotifyPropertyChangedFor(nameof(CanEditProfiles))]
    private bool busy;
    [ObservableProperty] private string? error;
    [ObservableProperty] private string? preferenceError;
    [ObservableProperty] private long total;
    [ObservableProperty] private int active;
    [ObservableProperty] private long failures;
    [ObservableProperty] private bool hasRequests;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NoAddresses))]
    private IReadOnlyList<string> addresses = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NoQuota))]
    private IReadOnlyList<string> limits = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Recent)), NotifyPropertyChangedFor(nameof(NoEvents))]
    private IReadOnlyList<ActivityItem> events = [];

    public async Task InitializeAsync()
    {
        await _preferences.LoadAsync();
        if (_closed) return;
        ApplyTheme();
        _timer.Start();
        await ControlCommand.ExecuteAsync("Start");
    }

    private void ApplyTheme()
    {
        App.ApplyPalette(Dark);
        Statistics.ApplyTheme(Dark);
        YAxes[0].LabelsPaint = new SolidColorPaint(Dark ? new SKColor(182, 199, 214) : new SKColor(80, 102, 120));
        OnPropertyChanged(nameof(Dark));
        OnPropertyChanged(nameof(CanChangeTheme));
    }

    private void Tick(object? sender, EventArgs e) => Refresh();

    internal void Refresh()
    {
        var state = _server.Snapshot;
        var translated = _language != _server.Language.CurrentLanguage;
        if (translated)
        {
            _language = _server.Language.CurrentLanguage;
            History.Translate();
            Statistics.Translate();
            Journal.Translate();
            Options.Translate();
            ProfileNotice = ProfileError = null;
            OnPropertyChanged("Item[]");
            OnPropertyChanged(nameof(English));
            OnPropertyChanged(nameof(PageTitle));
            if (_preferences.Invalid) PreferenceError = this["ThemeError"];
        }
        if (translated || state != _snapshot)
        {
            _snapshot = state;
            Error = state.ErrorKey is null ? null : _server.Language.Format(state.ErrorKey, state.FailedAddress ?? "");
            Addresses = state.Addresses.Take(100).ToArray();
            OnPropertyChanged(nameof(Status));
            OnPropertyChanged(nameof(Running));
            OnPropertyChanged(nameof(CanChangeLanguage));
            ControlCommand.NotifyCanExecuteChanged();
        }

        if (_server.Metrics is { } metrics)
        {
            if (Page == (int)DesktopPage.History) _ = History.RefreshAsync();
            if (Page == (int)DesktopPage.Statistics) _ = Statistics.RefreshAsync();
            var stats = metrics.GetStatistics();
            Active = stats.ActiveRequests;
            Failures = stats.FailedRequests;
            if (Total != stats.TotalRequests || _historyCount != stats.RequestHistoryCount)
            {
                Total = stats.TotalRequests;
                _historyCount = stats.RequestHistoryCount;
                var durations = metrics.GetRecentRequests(20).Reverse().Select(r => r.DurationSeconds).ToArray();
                HasRequests = durations.Length != 0;
                if (HasRequests)
                {
                    var step = Math.Max(0.001, durations.Max() / 3);
                    var magnitude = Math.Pow(10, Math.Floor(Math.Log10(step)));
                    YAxes[0].MinStep = Math.Ceiling(step / magnitude) * magnitude;
                    YAxes[0].MaxLimit = YAxes[0].MinStep * 3;
                }
                _bars.Values = durations;
            }
        }

        if (_server.History is { } history && _server.Settings is { } settings)
        {
            var current = settings.Current;
            var revision = history.Revision;
            if (translated || _logRevision != revision || !ReferenceEquals(current, _lastSettings))
            {
                _logRevision = revision;
                if (!ReferenceEquals(current, _lastSettings))
                {
                    _lastSettings = current;
                    Options.Sync(current.SharedCopy());
                }
                Events = history.GetLast(4).Reverse().Select(e => new ActivityItem(
                    e.Timestamp.ToLocalTime().ToString("HH:mm:ss"), _formatter.FormatMessage(e, current))).ToArray();
            }
            if (Page == (int)DesktopPage.Activity) _ = Journal.RefreshAsync();
        }

        if (!Busy)
        {
            var profiles = _server.RunningServices?.GetService<AdapterProfile[]>() ?? [];
            var limits = profiles.Where(p => p.Settings.Enabled).Take(100).SelectMany(p =>
                p.Keys.SelectMany((key, index) => DescribeQuota(p, key.Usage(), index))).Take(50).ToArray();
            if (!limits.SequenceEqual(Limits)) Limits = limits;
        }
    }

    private IEnumerable<string> DescribeQuota(AdapterProfile profile, KeyUsage usage, int index)
    {
        if (usage.Quota == null) yield break;
        foreach (var window in usage.Quota.Windows)
        {
            var unit = this[char.ToUpperInvariant(window.Name[0]) + window.Name[1..]];
            var stale = usage.Stale ? " · " + this["Stale"] : "";
            var remaining = window.Name is "rolling" or "weekly" or "monthly"
                ? $"{window.Remaining}%" : window.Remaining.ToString("N0");
            yield return $"{profile.Address.Authority}{profile.Address.AbsolutePath} · {this["Key"]} {index + 1} · {unit} {remaining}{stale}";
        }
    }

    private bool CanControl(string? action) => !_closed && !Busy && action switch
    {
        "Stop" or "Restart" => Running,
        "Start" => _server.Snapshot.State is ServerState.Stopped or ServerState.Error or ServerState.SetupRequired,
        _ => false
    };

    [RelayCommand(CanExecute = nameof(CanControl))]
    private Task ControlAsync(string action) => ExecuteAsync(async () =>
    {
        var result = await Task.Run(() => action switch
        {
            "Stop" => _server.StopAsync(_closing.Token),
            "Restart" => _server.RestartAsync(_closing.Token),
            _ => _server.StartAsync(_closing.Token)
        });
        SetupCancelled = result.State == ServerState.SetupRequired;
        await LoadProfilesAsync();
    });

    public bool SetupCancelled { get; private set; }

    [RelayCommand]
    private Task ClearJournalAsync() => ExecuteAsync(async () =>
    {
        if (_server.History is not { Count: > 0 } history || !Confirm(this["LogConfirm"])) return;
        await Task.Run(history.Clear, _closing.Token);
        Journal.Invalidate();
        await Journal.RefreshAsync();
    });

    [RelayCommand]
    private Task SaveOptionsAsync() => ExecuteAsync(async () =>
    {
        if (_server.Settings is not { } settings || _server.Snapshot.ErrorKey == "Server.SettingsFailed" ||
            !Options.TryBuild(settings.Shared, out var next)) return;
        if ((next.MaxLogEntries < _server.History?.Count || next.MaxRequestHistory < _server.Metrics?.HistoryCount ||
             next.MaxSessionHistory < _server.Metrics?.SessionCount) && !Confirm(this["TrimConfirm"])) return;
        await Task.Run(() => settings.SaveSharedAsync(next, _closing.Token), _closing.Token);
        Options.Accept(next);
    });

    [RelayCommand]
    private Task ResetHistoryAsync() => ExecuteAsync(async () =>
    {
        if (_server.Metrics is not { } metrics || !Confirm(this["HistoryConfirm"])) return;
        await Task.Run(metrics.ResetStatistics);
        _historyCount = -1;
        await History.RefreshAsync();
    });

    [RelayCommand]
    private Task LanguageAsync(string value) => ExecuteAsync(async () =>
    {
        if (_server.Settings is not { } settings || settings.Shared.Language == value) return;
        await settings.SaveSharedAsync(settings.Shared with { Language = value });
        BuildProfiles();
    });

    [RelayCommand]
    private Task ThemeAsync(string value) => ExecuteAsync(async () =>
    {
        await _preferences.SaveAsync(value == "Dark");
        ApplyTheme();
    });

    private async Task ExecuteAsync(Func<Task> work)
    {
        if (Busy || _closed) return;
        Busy = true;
        ControlCommand.NotifyCanExecuteChanged();
        if (!_preferences.Invalid) PreferenceError = null;
        try { await (_pending = work()); }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            PreferenceError = _server.Language["Settings.SaveFailed"];
        }
        finally
        {
            Busy = false;
            if (!_closed) Refresh();
            ControlCommand.NotifyCanExecuteChanged();
        }
    }

    public async Task CloseAsync()
    {
        _closed = true;
        _timer.Stop();
        _closing.Cancel();
        if (_pending != null)
        {
            try { await _pending; }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException or InvalidOperationException) { }
        }
        if (_loading != null) await _loading;
        await Task.Run(() => _server.DisposeAsync().AsTask());
    }

    public void Dispose()
    {
        _timer.Stop();
        _timer.Tick -= Tick;
        _closing.Dispose();
    }
}
