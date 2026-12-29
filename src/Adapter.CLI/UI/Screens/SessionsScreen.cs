using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Localization;
using OpenCodeGoAdapter.Metrics;
using Spectre.Console;
using Spectre.Console.Rendering;
using System.Globalization;

namespace OpenCodeGoAdapter.UI.Screens;

public sealed class SessionsScreen
{
    private const int PageSize = 12;

    private readonly MetricsCollector _metrics;
    private readonly ConsoleSettingsService _settings;
    private readonly LocalizationService _localization;

    private int _selectedIndex;
    private int _scrollOffset;

    public SessionsScreen(
        MetricsCollector metrics,
        ConsoleSettingsService settings,
        LocalizationService localization)
    {
        _metrics = metrics;
        _settings = settings;
        _localization = localization;
    }

    private const int RequestPageSize = 6;
    private int _requestOffset;
    private bool _details;

    public string? SelectedSessionId { get; private set; }

    private void RestoreSelection(List<SessionStatistics> sessions)
    {
        var index = sessions.FindIndex(s => s.SessionId == SelectedSessionId);
        if (index >= 0)
            _selectedIndex = index;

        NormalizeSelection(sessions.Count);
        SelectedSessionId = sessions.Count == 0 ? null : sessions[_selectedIndex].SessionId;
    }

    public IRenderable Render()
    {
        if (_details && SelectedSessionId is { } id)
            return RenderDetails(id);

        var sessions = GetSessions();
        RestoreSelection(sessions);
        var table = new Table()
            .Border(TableBorder.Rounded)
            .Expand();

        table.AddColumn("");
        table.AddColumn(_localization["Sessions.LastActivity"]);
        table.AddColumn(_localization["Sessions.Conversation"]);
        table.AddColumn(_localization["Sessions.Model"]);
        table.AddColumn(_localization["Sessions.Requests"]);

        for (var index = _scrollOffset;
             index < Math.Min(
                 sessions.Count,
                 _scrollOffset + PageSize);
             index++)
        {
            AddRow(
                table,
                sessions[index],
                index == _selectedIndex);
        }

        if (sessions.Count == 0)
        {
            table.AddRow(
                new Text(""),
                new Markup(
                    $"[grey]{_localization["Sessions.Empty"]}[/]"),
                new Text(""),
                new Text(""),
                new Text(""));
        }

        var position = sessions.Count == 0
            ? "0/0"
            : $"{_selectedIndex + 1}/{sessions.Count}";

        return new Rows(
            new Markup(
                $"[bold]{_localization["Sessions.Title"]}[/]"),
            new Text(""),
            table,
            new Text(""),
            new Markup(
                $"[grey]{position}  " +
                $"{_localization["Sessions.ListHint"]}[/]"));
    }

    public bool HandleAction(ConsoleInputAction action)
    {
        if (_details)
        {
            if (action is ConsoleInputAction.Back or ConsoleInputAction.ShowSessions)
            {
                _details = false;
                return true;
            }

            var delta = action switch
            {
                ConsoleInputAction.NavigateUp => -1,
                ConsoleInputAction.NavigateDown => 1,
                ConsoleInputAction.PageUp => -RequestPageSize,
                ConsoleInputAction.PageDown => RequestPageSize,
                _ => 0
            };
            _requestOffset = Math.Max(0, _requestOffset + delta);
            return delta != 0;
        }

        if (action == ConsoleInputAction.Activate)
        {
            _details = SelectedSessionId != null;
            _requestOffset = 0;
            return true;
        }

        var sessions = GetSessions();
        RestoreSelection(sessions);
        var count = sessions.Count;
        if (count == 0)
            return false;

        var nextIndex = action switch
        {
            ConsoleInputAction.NavigateUp => (_selectedIndex + count - 1) % count,
            ConsoleInputAction.NavigateDown => (_selectedIndex + 1) % count,
            ConsoleInputAction.PageUp => Math.Max(0, _selectedIndex - PageSize),
            ConsoleInputAction.PageDown => Math.Min(count - 1, _selectedIndex + PageSize),
            _ => -1
        };
        if (nextIndex < 0)
            return false;

        _selectedIndex = nextIndex;
        SelectedSessionId = sessions[_selectedIndex].SessionId;
        return true;
    }

    private IRenderable RenderDetails(string id)
    {
        var s = _metrics.GetSession(id);
        if (s == null)
            return new Text(_localization["Sessions.Expired"]);

        var requests = _metrics.GetSessionRequests(id, _settings.Current.MaxRequestHistory);
        _requestOffset = Math.Min(_requestOffset, Math.Max(0, requests.Count - RequestPageSize));
        static string Number(double? value) => value?.ToString("0.##") ?? "—";

        var table = new Table().Border(TableBorder.Rounded).Expand();
        foreach (var column in _localization["Sessions.Columns"].Split('|'))
            table.AddColumn(column);

        foreach (var r in requests.Skip(_requestOffset).Take(RequestPageSize))
        {
            table.AddRow(
                new Text(r.StartedAt.ToLocalTime().ToString(_settings.Current.TimestampFormat)),
                new Text(r.Initiator ?? "—"),
                new Text(r.Route is { } route ? _localization["Route.Short." + route] : "—"),
                new Text($"{r.Outcome} {r.StatusCode}"),
                new Text($"{Number(r.InputTokens)}/{Number(r.OutputTokens)}"),
                new Text(Number(r.DurationSeconds)),
                new Text(Number(r.TTFTSeconds)),
                new Text(Number(r.TokensPerSecond)));
        }

        var position = requests.Count == 0 ? "0/0" :
            $"{_requestOffset + 1}–{Math.Min(requests.Count, _requestOffset + RequestPageSize)}/{requests.Count}";
        return new Rows(
            new Text($"{_localization["Sessions.Details"]}  {ShortId(id)}  {s.ResolutionMethod}  {s.Profile}", new Style(Color.Yellow)),
            new Text($"{s.FirstRequestAt.LocalDateTime:G} → {s.LastRequestAt.LocalDateTime:G}   {DisplayText.Model(s.LastModel)}   {s.LastInitiator ?? "—"}"),
            new Text($"{_localization["Sessions.Requests"]} {s.TotalRequests}   USER {s.UserRequests}   AGENT {s.AgentRequests}"),
            new Text($"{_localization["Sessions.Outcomes"]}  {s.SuccessfulRequests}/{s.FailedRequests}/{s.CancelledRequests}/{s.TimedOutRequests}"),
            new Text($"In/Out/Cache {Number(s.InputTokens)}/{Number(s.OutputTokens)}/{Number(s.CachedTokens)}   Tool Calls {Number(s.ToolCalls)}   {s.ResponseBytes:N0} B"),
            new Text($"{_localization["Sessions.Averages"]}  {Number(s.AverageDurationSeconds)} / {Number(s.AverageTTFTSeconds)} / {Number(s.AverageTokensPerSecond)}"),
            table,
            new Text($"{position}  {_localization["Sessions.DetailHint"]}"));
    }
    private List<SessionStatistics> GetSessions()
    {
        return _metrics
            .GetSessions(_settings.Current.MaxSessionHistory)
            .ToList();
    }

    private void AddRow(
        Table table,
        SessionStatistics session,
        bool selected)
    {
        var style = selected ? "yellow" : "default";

        table.AddRow(
            new Markup(selected ? "[yellow]>[/]" : " "),
            Cell(
                session.LastRequestAt
                    .ToLocalTime()
                    .ToString(
                        _settings.Current.TimestampFormat,
                        CultureInfo.InvariantCulture),
                style),
            Cell(session.Profile == null ? ShortId(session.SessionId) : $"{session.Profile} · {ShortId(session.SessionId)}", style),
            Cell(DisplayText.Model(session.LastModel), style),
            Cell(
                session.TotalRequests.ToString(
                    "N0",
                    CultureInfo.InvariantCulture),
                style));
    }

    private static Markup Cell(string value, string style)
    {
        return new Markup(
            $"[{style}]{Markup.Escape(value)}[/]");
    }

    private void NormalizeSelection(int count)
    {
        if (count == 0)
        {
            _selectedIndex = 0;
            _scrollOffset = 0;
            return;
        }

        _selectedIndex = NormalizeIndex(
            _selectedIndex,
            count);

        if (_selectedIndex < _scrollOffset)
        {
            _scrollOffset = _selectedIndex;
        }

        if (_selectedIndex >= _scrollOffset + PageSize)
        {
            _scrollOffset =
                _selectedIndex - PageSize + 1;
        }

        _scrollOffset = Math.Clamp(
            _scrollOffset,
            0,
            Math.Max(0, count - PageSize));
    }

    private static int NormalizeIndex(int index, int count)
    {
        return Math.Clamp(index, 0, count - 1);
    }

    private static string ShortId(string sessionId)
    {
        return sessionId.Length <= 8
            ? sessionId
            : sessionId[..8];
    }
}
