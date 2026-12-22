using OpenCodeGoAdapter.Metrics;
using OpenCodeGoAdapter.UI.Screens;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace OpenCodeGoAdapter.UI;

/// <summary>
/// Builds console UI frames without performing input/output operations.
/// </summary>
public sealed class ConsoleRenderer
{
    private readonly DashboardRenderer _dashboardRenderer;
    private readonly SettingsScreen _settingsScreen;
    private readonly SessionsScreen _sessionsScreen;

    public ConsoleRenderer(
        DashboardRenderer dashboardRenderer,
        SettingsScreen settingsScreen,
        SessionsScreen sessionsScreen)
    {
        _dashboardRenderer = dashboardRenderer;
        _settingsScreen = settingsScreen;
        _sessionsScreen = sessionsScreen;
    }

    public IRenderable Render(
        ScreenTypeEnum screen,
        ApplicationStatistics statistics,
        bool isPaused)
    {
        ArgumentNullException.ThrowIfNull(statistics);

        if (screen == ScreenTypeEnum.Dashboard)
        {
            return _dashboardRenderer.Render(statistics, isPaused);
        }
        if (screen == ScreenTypeEnum.Settings)
        {
            return _settingsScreen.Render();
        }
        if (screen == ScreenTypeEnum.Sessions)
        {
            return _sessionsScreen.Render();
        }

        var status = isPaused
            ? "[yellow]PAUSED[/]"
            : "[green]RUNNING[/]";

        var content = new Rows(
            new Markup(
                $"[bold]{Markup.Escape(screen.ToString())}[/]  {status}"),
            new Text(""),
            CreateSummary(statistics),
            new Text(""),
            new Rule(),
            new Markup(
                "[grey]F1 Help  F2 Settings  F3 Sessions  " +
                "F4 Statistics  F6 Language  F7 Pause  " +
                "F8 Console  F10 Exit[/]"));

        return new Panel(content)
        {
            Header = new PanelHeader(
                " OpenCode Go Adapter [grey]v1.1.0[/] "),
            Border = BoxBorder.Rounded
        }.Expand();
    }

    private static IRenderable CreateSummary(
        ApplicationStatistics statistics)
    {
        var grid = new Grid();

        grid.AddColumn();
        grid.AddColumn();

        AddRow(
            grid,
            "UPTIME",
            FormatUptime(statistics.Uptime));

        AddRow(
            grid,
            "ACTIVE",
            statistics.ActiveRequests.ToString());

        AddRow(
            grid,
            "REQUESTS",
            statistics.TotalRequests.ToString());

        AddRow(
            grid,
            "SUCCESS",
            statistics.SuccessfulRequests.ToString());

        AddRow(
            grid,
            "ERRORS",
            statistics.FailedRequests.ToString());

        AddRow(
            grid,
            "SESSIONS",
            statistics.TrackedSessions.ToString());

        AddRow(
            grid,
            "TOKENS",
            FormatNumber(statistics.TotalTokens));

        return grid;
    }

    private static void AddRow(
        Grid grid,
        string name,
        string value)
    {
        grid.AddRow(
            new Text($"[grey]{name}[/]"),
            new Text(value));
    }

    private static string FormatUptime(TimeSpan uptime)
    {
        return $"{(int)uptime.TotalHours:00}:" +
               $"{uptime.Minutes:00}:" +
               $"{uptime.Seconds:00}";
    }

    private static string FormatNumber(long? value)
    {
        return value?.ToString("N0") ?? "—";
    }
}