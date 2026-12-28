using Microsoft.Extensions.Options;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Localization;
using OpenCodeGoAdapter.Logging;

namespace OpenCodeGoAdapter.Hosting;

public static class AdapterStartup
{
    public static bool CheckReadiness(this WebApplication app)
    {
        if (app.Services.GetRequiredService<AdapterProfile[]>().Length > 0) return true;
        var credentials = app.Services.GetRequiredService<CredentialService>();
        credentials.Load();
        return credentials.Ready;
    }

    internal static void ConfigureStartup(this WebApplication app)
    {
        var services = app.Services;
        var profiles = services.GetRequiredService<AdapterProfile[]>();
        var language = services.GetRequiredService<LocalizationService>();
        var settings = services.GetRequiredService<ConsoleSettingsService>();
        var logger = services.GetRequiredService<AdapterLogger>();
        services.GetRequiredService<ILoggerFactory>().AddProvider(new AdapterLogProvider(logger));
        if (services.GetRequiredService<CredentialService>().ReadFailed)
            logger.Warning("Connection.ReadFailed");
        var options = services.GetRequiredService<IOptions<OpenCodeAdapterOptions>>().Value;
        app.Lifetime.ApplicationStarted.Register(() =>
        {
            logger.Information("Startup.Application", AdapterVersion.Value);
            if (profiles.Length == 0)
                logger.Information("Startup.Endpoint", options.ApiBaseUrl);
            foreach (var profile in profiles.Where(p => p.Settings.Enabled))
                logger.Information("Startup.Endpoint", profile.Settings.Url);
            if (profiles.Length == 0)
            {
                logger.Information("Startup.Provider", "OpenCode Go");
                logger.Information("Startup.Session", "Conversation Anchor");
            }
            logger.Information("Startup.LoggingMode", language[$"LogMode.{settings.Current.LogMode}"]);
            logger.Information("Startup.Language", language.CurrentLanguage.ToUpperInvariant());
            logger.Information("Application.Started");
        });
        app.Lifetime.ApplicationStopping.Register(() => logger.Information("Application.Stopping"));
    }
}
