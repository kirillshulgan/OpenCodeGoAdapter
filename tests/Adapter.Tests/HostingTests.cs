using OpenCodeGoAdapter.Credentials;
using Microsoft.Extensions.Hosting;
using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.UI;

namespace Adapter.Tests;

public sealed class HostingTests
{
    [Fact]
    public void TerminalServicesBelongToStandaloneCli()
    {
        var cli = typeof(ConsoleHostedService).Assembly;
        Assert.Equal("AdapterCLI", cli.GetName().Name);
        Assert.Same(cli, typeof(ConsoleLogWriter).Assembly);
        Assert.Same(cli, typeof(KeyboardHandler).Assembly);
        Assert.Same(cli, typeof(ConsoleStartup).Assembly);
        Assert.NotNull(cli.EntryPoint);
        Assert.DoesNotContain(cli.GetReferencedAssemblies(), reference =>
            reference.Name is "AdapterDesktop" or "PresentationFramework" or "OpenCodeGoAdapter");
    }

    private static void Register(WebApplicationBuilder builder)
    {
        var paths = builder.GetDataPaths();
        builder.Services.AddAdapterCore(paths);
        builder.AddAdapterServer(AdapterProfiles.Load(paths));
        builder.Services.AddAdapterConsole();
    }

    [Fact]
    public async Task ProviderClientUsesApplicationVersion()
    {
        var root = Directory.CreateTempSubdirectory("AdapterVersion-");
        try
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                ContentRootPath = root.FullName,
                Args = ["--data-directory", root.FullName]
            });
            Register(builder);
            builder.Services.PostConfigure<OpenCodeAdapterOptions>(options =>
                options.UseCredentials(new CredentialService(new CredentialStore(new ApplicationPaths(root.FullName)),
                    "test-local", "test-upstream")));
            await using var app = builder.Build();
            using var client = app.Services.GetRequiredService<IHttpClientFactory>()
                .CreateClient(OpenCodeProxyService.HttpClientName);
            Assert.Null(client.DefaultRequestHeaders.Authorization);
            Assert.Equal($"OpenCodeGoAdapter/{OpenCodeGoAdapter.AdapterVersion.Value}",
                client.DefaultRequestHeaders.UserAgent.ToString());
        }
        finally { root.Delete(recursive: true); }
    }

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

            Register(builder);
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
        Register(builder);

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
