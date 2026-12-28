using OpenCodeGoAdapter.Metrics;
using OpenCodeGoAdapter.UI.Screens;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace OpenCodeGoAdapter.UI;

/// <summary>
/// Builds console UI frames without performing input/output operations.
/// </summary>
public sealed class ConsoleRenderer(
    DashboardRenderer dashboard,
    SettingsScreen settings,
    SessionsScreen sessions,
    StatisticsScreen statisticsScreen,
    HelpScreen help)
{
    public IRenderable Render(
        ScreenTypeEnum screen,
        ApplicationStatistics statistics,
        bool isPaused) => screen switch
    {
        ScreenTypeEnum.Dashboard => dashboard.Render(statistics, isPaused),
        ScreenTypeEnum.Settings => settings.Render(),
        ScreenTypeEnum.Sessions => sessions.Render(),
        ScreenTypeEnum.Statistics => statisticsScreen.Render(statistics),
        ScreenTypeEnum.Help => help.Render(),
        _ => throw new ArgumentOutOfRangeException(nameof(screen))
    };
}