using Microsoft.Extensions.Options;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Localization;
using OpenCodeGoAdapter.Logging;
using OpenCodeGoAdapter.Metrics;
using OpenCodeGoAdapter.Proxy;
using OpenCodeGoAdapter.Sessions;
using OpenCodeGoAdapter.UI;
using OpenCodeGoAdapter.UI.Screens;
using System.Net.Http.Headers;
using System.Text;

Console.OutputEncoding = Encoding.UTF8;

const string applicationVersion = "1.1.0";

var builder = WebApplication.CreateBuilder(args);


// ============================================================
// 1. Application configuration
// ============================================================

builder.Services
    .AddOptions<OpenCodeAdapterOptions>()
    .BindConfiguration(
        OpenCodeAdapterOptions.SectionName)
    .ValidateDataAnnotations()
    .Validate(
        options =>
            OpenCodeAdapterOptions.IsValidListenUrl(
                options.ListenUrl),
        "ListenUrl must be a valid HTTP loopback URL.")
    .Validate(
        options =>
            OpenCodeAdapterOptions.IsValidUpstreamUrl(
                options.UpstreamBaseUrl),
        "UpstreamBaseUrl must be a valid HTTPS URL ending with '/'.")
    .Validate(
        options =>
            options.AdapterKey != "your-local-adapter-key",
        "Replace the example AdapterKey with a real key.")
    .Validate(
        options =>
            options.UpstreamApiKey != "your-opencode-api-key",
        "Replace the example UpstreamApiKey with a real key.")
    .ValidateOnStart();

var initialConfig = builder.Configuration
    .GetSection(OpenCodeAdapterOptions.SectionName)
    .Get<OpenCodeAdapterOptions>()
    ?? new OpenCodeAdapterOptions();

var listenUrl = initialConfig.ListenUrl;

builder.WebHost.UseUrls(listenUrl);


// ============================================================
// 2. ASP.NET Core logging
// ============================================================

builder.Logging.ClearProviders();

builder.Logging.AddSimpleConsole(options =>
{
    options.SingleLine = true;
    options.TimestampFormat = "HH:mm:ss ";
});


// ============================================================
// 3. Application services
// ============================================================

builder.Services.AddSingleton<LocalizationService>();

builder.Services.AddSingleton<ConsoleSettingsService>();

builder.Services.AddSingleton<LogBuffer>();

builder.Services.AddSingleton<RequestLogFormatter>();

builder.Services.AddSingleton<AdapterLogger>();

builder.Services.AddHostedService<ConsoleLogWriter>();

builder.Services.AddSingleton<SessionResolver>();

builder.Services.AddSingleton<MetricsCollector>();

builder.Services.AddSingleton<OpenCodeProxyService>();

// Console UI

builder.Services.AddSingleton<KeyboardHandler>();

builder.Services.AddSingleton<ConsoleRenderer>();

builder.Services.AddSingleton<ConsoleUiState>();

builder.Services.AddHostedService<ConsoleHostedService>();

builder.Services.AddSingleton<DashboardRenderer>();

builder.Services.AddSingleton<SettingsScreen>();

builder.Services.AddSingleton<SessionsScreen>();


// ============================================================
// 4. OpenCode Go HTTP client
// ============================================================

builder.Services
    .AddHttpClient(
    OpenCodeProxyService.HttpClientName,
    (sp, client) =>
    {
        var options = sp
            .GetRequiredService<
                IOptions<OpenCodeAdapterOptions>>()
            .Value;

        client.BaseAddress = new Uri(
            options.UpstreamBaseUrl);

        client.Timeout = Timeout.InfiniteTimeSpan;

        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue(
                "Bearer",
                options.UpstreamApiKey);

        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            $"OpenCodeGoAdapter/{applicationVersion}");
    })
    .RemoveAllLoggers()
    .ConfigurePrimaryHttpMessageHandler(sp =>
    {
        var options = sp
            .GetRequiredService<
                IOptions<OpenCodeAdapterOptions>>()
            .Value;

        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,

            UseCookies = false,

            ConnectTimeout = TimeSpan.FromSeconds(
                options.ConnectTimeoutSeconds),

            PooledConnectionLifetime = TimeSpan.FromMinutes(
                options.PooledConnectionLifetimeMinutes)
        };
    });


// ============================================================
// 5. Application initialization
// ============================================================

var app = builder.Build();

var adapterOptions = app.Services.GetRequiredService<IOptions<OpenCodeAdapterOptions>>().Value;

var localization = app.Services.GetRequiredService<LocalizationService>();

var consoleSettingsService = app.Services.GetRequiredService<ConsoleSettingsService>();

consoleSettingsService.SettingsChanged += settings =>
{
    localization.SetLanguage(settings.Language);
};

await consoleSettingsService.LoadAsync();

var configuredLanguage = consoleSettingsService.Current.Language;

if (!string.Equals(localization.CurrentLanguage, configuredLanguage, StringComparison.OrdinalIgnoreCase)
    && localization.IsLanguageSupported(configuredLanguage))
{
    localization.SetLanguage(configuredLanguage);
}

var adapterLogger = app.Services.GetRequiredService<AdapterLogger>();

var metricsCollector = app.Services.GetRequiredService<MetricsCollector>();

// ============================================================
// 6. Application lifetime
// ============================================================

app.Lifetime.ApplicationStarted.Register(() =>
{
    var settings = consoleSettingsService.Current;
    adapterLogger.Information("Startup.Application", applicationVersion);
    adapterLogger.Information("Startup.Endpoint", $"{listenUrl.TrimEnd('/')}/v1");
    adapterLogger.Information("Startup.Provider", "OpenCode Go");
    adapterLogger.Information("Startup.Session", "Conversation Anchor");
    adapterLogger.Information("Startup.LoggingMode", localization[$"LogMode.{settings.LogMode}"]);
    adapterLogger.Information("Startup.Language", localization.CurrentLanguage.ToUpperInvariant());
    adapterLogger.Information("Application.Started");
});

app.Lifetime.ApplicationStopping.Register(() =>
{
    adapterLogger.Information("Application.Stopping");
});

app.UseMiddleware<AuthenticationMiddleware>();

app.MapProxyEndpoints(applicationVersion);

await app.RunAsync();