using OpenCodeGoAdapter.Credentials;
using Microsoft.Extensions.Hosting;
using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.UI;

namespace Adapter.Tests;

public sealed class HostingTests
{
    [Theory]
    [InlineData(false, "ru")]
    [InlineData(true, "en")]
    public async Task SettingsUseEmbeddedTemplateOrLegacyFileOnlyOnce(bool legacy, string language)
    {
        var root = Directory.CreateTempSubdirectory("AdapterSettings-");
        try
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = root.FullName });
            var paths = new ApplicationPaths(Path.Combine(root.FullName, "profile"));
            var oldFile = Path.Combine(root.FullName, "consolesettings.json");
            if (legacy)
                await File.WriteAllTextAsync(oldFile, """{"Language":"en"}""");

            builder.AddAdapter();
            builder.Services.AddSingleton(paths);
            await using var app = builder.Build();
            var localization = app.Services.GetRequiredService<LocalizationService>();
            Assert.Contains("en", localization.AvailableLanguages);
            Assert.Contains("ru", localization.AvailableLanguages);
            Assert.Contains("consolesettings.json", typeof(ConsoleSettingsService).Assembly.GetManifestResourceNames());

            var settings = app.Services.GetRequiredService<ConsoleSettingsService>();
            await settings.LoadAsync();
            Assert.Equal(language, settings.Current.Language);
            Assert.True(File.Exists(paths.SettingsPath));
            await settings.SaveAsync(settings.Current with { MaxLogEntries = 123 });
            await settings.LoadAsync();
            Assert.Equal(123, settings.Current.MaxLogEntries);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    public async Task ServiceGraphIsValidAndWriterOutlivesConsole(string environment)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.Host.UseDefaultServiceProvider(options =>
        {
            options.ValidateScopes = true;
            options.ValidateOnBuild = true;
        });
        builder.AddAdapter();

        var hosted = builder.Services
            .Where(s => s.ServiceType == typeof(IHostedService))
            .Select(s => s.ImplementationType)
            .Where(t => t == typeof(ConsoleLogWriter) || t == typeof(ConsoleHostedService));
        Assert.Equal(new[] { typeof(ConsoleLogWriter), typeof(ConsoleHostedService) }, hosted);

        await using var app = builder.Build();
        using var scope = app.Services.CreateScope();
        foreach (var type in new[] { typeof(ConsoleSettingsService), typeof(CredentialService),
                     typeof(MetricsCollector), typeof(ConsoleUiState), typeof(LogBuffer) })
            Assert.Same(app.Services.GetRequiredService(type), scope.ServiceProvider.GetRequiredService(type));
    }
}
