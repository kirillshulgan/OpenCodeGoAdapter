using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.Logging;

namespace Adapter.Desktop;

public sealed record JournalRow(string Time, string Level, string Message, bool Error, bool Warning);

public sealed partial class JournalViewModel : ObservableObject
{
    private readonly AdapterServer _server;
    private readonly RequestLogFormatter _formatter;
    private long _revision = -1;
    private ConsoleSettings? _settings;
    private int _generation;
    private bool _reading;
    private bool _more;
    private int _bufferCount;

    internal JournalViewModel(AdapterServer server)
    {
        _server = server;
        _formatter = new RequestLogFormatter(server.Language);
    }

    public string this[string key] => _server.Language["Desktop.Log" + key];
    public bool CanClear => _bufferCount > 0;
    public string Hint => _server.History == null ? this["Unavailable"] : _revision < 0 ? this["Loading"]
        : _bufferCount == 0 ? _server.Language["Desktop.EmptyEvents"] : Rows.Count == 0 ? this["NoMatch"]
        : _server.Language.Format(_more ? "Desktop.LogLimited" : "Desktop.LogCount", Rows.Count, _bufferCount);

    [ObservableProperty] private string search = "";
    [ObservableProperty] private int level;
    [ObservableProperty] private IReadOnlyList<JournalRow> rows = [];
    partial void OnSearchChanged(string value) => Invalidate();
    partial void OnLevelChanged(int value) => Invalidate();

    [RelayCommand]
    private void Reset()
    {
        Search = "";
        Level = 0;
    }

    internal void Invalidate()
    {
        _generation++;
        _revision = -1;
        Rows = [];
        OnPropertyChanged(nameof(Hint));
    }

    internal void Translate()
    {
        OnPropertyChanged("Item[]");
        Invalidate();
    }

    internal async Task RefreshAsync()
    {
        if (_reading || _server.History is not { } buffer || _server.Settings?.Current is not { } current) return;
        var revision = buffer.Revision;
        if (revision == _revision && ReferenceEquals(current, _settings)) return;
        var generation = _generation;
        var searchText = Search.Trim();
        var filter = Level > 0 ? (LogLevel?)Level : null;
        _reading = true;
        try
        {
            var result = await Task.Run(() =>
            {
                var snapshot = buffer.GetSnapshot();
                var matches = new List<JournalRow>();
                for (var i = snapshot.Count - 1; i >= 0; i--)
                {
                    var entry = snapshot[i];
                    if (filter.HasValue && entry.Level != filter) continue;
                    // Search only the same sanitized, localized text that will be displayed.
                    var message = _formatter.FormatMessage(entry, current);
                    if (!message.Contains(searchText, StringComparison.OrdinalIgnoreCase)) continue;
                    if (matches.Count == 100) return (snapshot.Count, matches, more: true);
                    matches.Add(new(entry.Timestamp.ToLocalTime().ToString("HH:mm:ss"),
                        RequestLogFormatter.GetLevelName(entry.Level), message,
                        entry.Level >= LogLevel.Error, entry.Level == LogLevel.Warning));
                }
                return (snapshot.Count, matches, more: false);
            });
            if (generation != _generation || !ReferenceEquals(current, _server.Settings?.Current)) return;
            _revision = revision;
            _settings = current;
            _bufferCount = result.Count;
            _more = result.more;
            Rows = result.matches;
            OnPropertyChanged(nameof(CanClear));
            OnPropertyChanged(nameof(Hint));
        }
        finally { _reading = false; }
    }
}
