using Microsoft.Extensions.Options;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Localization;
using OpenCodeGoAdapter.Logging;
using OpenCodeGoAdapter.UI.Screens;

namespace OpenCodeGoAdapter.Hosting;

public static class AdapterStartup
{
    public static async Task<bool> InitializeAdapterAsync(this WebApplication app)
    {
        var services = app.Services;
        var language = services.GetRequiredService<LocalizationService>();
        var settings = services.GetRequiredService<ConsoleSettingsService>();
        settings.SettingsChanged += current => language.SetLanguage(current.Language);
        await settings.LoadAsync();
        language.SetLanguage(settings.Current.Language);

        // Resolving validated options or the logger before setup would reject the first launch.
        var credentials = services.GetRequiredService<CredentialService>();
        credentials.Load();
        if (credentials.ReadFailed)
        {
            Console.Error.WriteLine(language["Connection.ReadFailed"]);
            Console.Error.WriteLine(credentials.Location);
            if (!credentials.Ready)
                return StartupFailed();
        }

        if (!credentials.Ready)
        {
            if (Console.IsInputRedirected || Console.IsOutputRedirected ||
                (credentials.LocalFromEnvironment && !CredentialService.IsValid(credentials.LocalKey)) ||
                (credentials.UpstreamFromEnvironment && !CredentialService.IsValid(credentials.UpstreamKey)) ||
                (credentials.LocalFromEnvironment && credentials.UpstreamFromEnvironment))
            {
                Console.Error.WriteLine(language["Connection.Missing"]);
                return StartupFailed();
            }

            var url = app.Configuration["OpenCodeAdapter:ListenUrl"] ?? OpenCodeAdapterOptions.DefaultListenUrl;
            var firstRun = services.GetRequiredService<ConnectionScreen>();
            var saved = await firstRun.ShowAsync(true, url, CancellationToken.None);
            Console.Clear();
            if (!saved)
                return false;
            Console.WriteLine(language["Connection.Saved"]);
        }

        var logger = services.GetRequiredService<AdapterLogger>();
        services.GetRequiredService<ILoggerFactory>().AddProvider(new AdapterLogProvider(logger));
        var options = services.GetRequiredService<IOptions<OpenCodeAdapterOptions>>().Value;
        app.Lifetime.ApplicationStarted.Register(() =>
        {
            logger.Information("Startup.Application", AdapterVersion.Value);
            logger.Information("Startup.Endpoint", options.ApiBaseUrl);
            logger.Information("Startup.Provider", "OpenCode Go");
            logger.Information("Startup.Session", "Conversation Anchor");
            logger.Information("Startup.LoggingMode", language[$"LogMode.{settings.Current.LogMode}"]);
            logger.Information("Startup.Language", language.CurrentLanguage.ToUpperInvariant());
            logger.Information("Application.Started");
            logger.Information("Connection.Shortcut");
        });
        app.Lifetime.ApplicationStopping.Register(() => logger.Information("Application.Stopping"));
        return true;
    }

    private static bool StartupFailed()
    {
        Environment.ExitCode = 1;
        return false;
    }
}
