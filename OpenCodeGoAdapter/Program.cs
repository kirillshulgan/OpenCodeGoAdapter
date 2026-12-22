using OpenCodeGoAdapter.Credentials;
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
var paths = builder.Configuration["data-directory"] is { Length: > 0 } directory
    ? new ApplicationPaths(directory)
    : ApplicationPaths.ForCurrentUser();
var credentials = new CredentialService(new CredentialStore(paths),
    Environment.GetEnvironmentVariable("OpenCodeAdapter__AdapterKey"),
    Environment.GetEnvironmentVariable("OpenCodeAdapter__UpstreamApiKey"));
builder.Services.AddSingleton(paths);
builder.Services.AddSingleton(credentials);
builder.Services.AddSingleton<ConnectionScreen>();
builder.Services.AddSingleton<ConnectionTerminal>();


// ============================================================
// 1. Application configuration
// ============================================================

builder.Services
    .AddOptions<OpenCodeAdapterOptions>()
    .BindConfiguration(
        OpenCodeAdapterOptions.SectionName)
    .PostConfigure(options => options.UseCredentials(credentials))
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
    .Validate(o => CredentialService.IsValid(o.AdapterKey) && CredentialService.IsValid(o.UpstreamApiKey),
        "Keys must contain only printable ASCII without whitespace.")
    .ValidateOnStart();

var initialConfig = builder.Configuration
    .GetSection(OpenCodeAdapterOptions.SectionName)
    .Get<OpenCodeAdapterOptions>()
    ?? new OpenCodeAdapterOptions();

var listenUrl = initialConfig.ListenUrl;

if (!OpenCodeAdapterOptions.IsValidListenUrl(listenUrl))
    throw new InvalidOperationException("ListenUrl must be a valid HTTP loopback URL.");

// Do not allow ASPNETCORE_URLS or Kestrel:Endpoints to add public listeners.
var endpoint = new Uri(listenUrl);
builder.WebHost.ConfigureKestrel(server =>
{
    server.Configure(new ConfigurationBuilder().Build(), reloadOnChange: false);
    if (endpoint.Host == "localhost")
        server.ListenLocalhost(endpoint.Port);
    else
        server.Listen(System.Net.IPAddress.Parse(endpoint.DnsSafeHost), endpoint.Port);
});


// ============================================================
// 2. ASP.NET Core logging
// ============================================================

builder.Logging.ClearProviders();

// The adapter provider is attached after console settings are loaded.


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
builder.Services.AddSingleton<StatisticsScreen>();
builder.Services.AddSingleton<HelpScreen>();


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

await using var app = builder.Build();

var localization = app.Services.GetRequiredService<LocalizationService>();

var consoleSettingsService = app.Services.GetRequiredService<ConsoleSettingsService>();

consoleSettingsService.SettingsChanged += settings =>
{
    localization.SetLanguage(settings.Language);
};

await consoleSettingsService.LoadAsync();
localization.SetLanguage(consoleSettingsService.Current.Language);

credentials.Load();
if (credentials.ReadFailed)
{
    Console.Error.WriteLine(localization["Connection.ReadFailed"]);
    Console.Error.WriteLine(credentials.Location);
    if (!credentials.Ready)
    {
        Environment.ExitCode = 1;
        return;
    }
}

if (!credentials.Ready)
{
    if (Console.IsInputRedirected || Console.IsOutputRedirected ||
        (credentials.LocalFromEnvironment && !CredentialService.IsValid(credentials.LocalKey)) ||
        (credentials.UpstreamFromEnvironment && !CredentialService.IsValid(credentials.UpstreamKey)) ||
        (credentials.LocalFromEnvironment && credentials.UpstreamFromEnvironment))
    {
        Console.Error.WriteLine(localization["Connection.Missing"]);
        Environment.ExitCode = 1;
        return;
    }

    var firstRun = app.Services.GetRequiredService<ConnectionScreen>();
    if (!await firstRun.ShowAsync(true, listenUrl, CancellationToken.None))
    {
        Console.Clear();
        return;
    }
    Console.Clear();
    Console.WriteLine(localization["Connection.Saved"]);
}

var adapterLogger = app.Services.GetRequiredService<AdapterLogger>();
app.Services.GetRequiredService<ILoggerFactory>()
    .AddProvider(new AdapterLogProvider(adapterLogger));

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
    adapterLogger.Information("Connection.Shortcut");
});

app.Lifetime.ApplicationStopping.Register(() =>
{
    adapterLogger.Information("Application.Stopping");
});

app.UseMiddleware<AuthenticationMiddleware>();

app.MapProxyEndpoints(applicationVersion);

await app.RunAsync();
