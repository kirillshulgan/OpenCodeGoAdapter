using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Localization;
using OpenCodeGoAdapter.Metrics;
using OpenCodeGoAdapter.UI;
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

    /// <summary>
    /// The session currently selected for the future details view.
    /// </summary>
    public string? SelectedSessionId
    {
        get
        {
            var sessions = GetSessions();

            return sessions.Count == 0
                ? null
                : sessions[NormalizeIndex(
                    _selectedIndex,
                    sessions.Count)].SessionId;
        }
    }

    public IRenderable Render()
    {
        var sessions = GetSessions();
        NormalizeSelection(sessions.Count);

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
        var count = GetSessions().Count;

        switch (action)
        {
            case ConsoleInputAction.NavigateUp:
                if (count > 0)
                {
                    _selectedIndex =
                        (_selectedIndex - 1 + count) % count;
                }

                return true;

            case ConsoleInputAction.NavigateDown:
                if (count > 0)
                {
                    _selectedIndex =
                        (_selectedIndex + 1) % count;
                }

                return true;

            case ConsoleInputAction.PageUp:
                if (count > 0)
                {
                    _selectedIndex = Math.Max(
                        0,
                        _selectedIndex - PageSize);
                }

                return true;

            case ConsoleInputAction.PageDown:
                if (count > 0)
                {
                    _selectedIndex = Math.Min(
                        count - 1,
                        _selectedIndex + PageSize);
                }

                return true;

            default:
                return false;
        }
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
                        "MM-dd HH:mm:ss",
                        CultureInfo.InvariantCulture),
                style),
            Cell(ShortId(session.SessionId), style),
            Cell(session.LastModel ?? "—", style),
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