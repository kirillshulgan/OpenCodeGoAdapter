using OpenCodeGoAdapter.Logging;
using OpenCodeGoAdapter.UI;
using OpenCodeGoAdapter.UI.Screens;

namespace OpenCodeGoAdapter.Hosting;

public static class ConsoleHosting
{
    public static void AddAdapterConsole(this IServiceCollection services)
    {
        services.AddSingleton<ProfileScreen>();
        services.AddSingleton<KeyboardHandler>();
        services.AddSingleton<ConsoleUiState>();
        services.AddSingleton<ConnectionTerminal>();
        services.AddSingleton<ConnectionScreen>();
        services.AddSingleton<DashboardRenderer>();
        services.AddSingleton<SettingsScreen>();
        services.AddSingleton<SessionsScreen>();
        services.AddSingleton<StatisticsScreen>();
        services.AddSingleton<HelpScreen>();
        services.AddSingleton<ConsoleRenderer>();

        // Services stop in reverse order. Release the terminal before draining the log queue.
        services.AddHostedService<ConsoleLogWriter>();
        services.AddHostedService<ConsoleHostedService>();
    }
}
