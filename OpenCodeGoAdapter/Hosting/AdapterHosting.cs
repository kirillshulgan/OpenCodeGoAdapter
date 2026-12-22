using Microsoft.Extensions.Options;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Localization;
using OpenCodeGoAdapter.Logging;
using OpenCodeGoAdapter.Metrics;
using OpenCodeGoAdapter.Proxy;
using OpenCodeGoAdapter.Sessions;
using OpenCodeGoAdapter.UI;
using OpenCodeGoAdapter.UI.Screens;
using System.Net;
using System.Net.Http.Headers;

namespace OpenCodeGoAdapter.Hosting;

public static class AdapterHosting
{
    public static void AddAdapter(this WebApplicationBuilder builder)
    {
        var config = builder.Configuration;
        var services = builder.Services;
        var paths = config["data-directory"] is { Length: > 0 } directory
            ? new ApplicationPaths(directory)
            : ApplicationPaths.ForCurrentUser();
        var credentials = new CredentialService(new CredentialStore(paths),
            Environment.GetEnvironmentVariable("OpenCodeAdapter__AdapterKey"),
            Environment.GetEnvironmentVariable("OpenCodeAdapter__UpstreamApiKey"));

        ConfigureListener(builder);
        builder.Logging.ClearProviders();
        services.AddSingleton(paths);
        services.AddSingleton(credentials);
        services.AddOptions<OpenCodeAdapterOptions>()
            .BindConfiguration(OpenCodeAdapterOptions.SectionName)
            .PostConfigure(options => options.UseCredentials(credentials))
            .ValidateDataAnnotations()
            .Validate(o => OpenCodeAdapterOptions.IsValidListenUrl(o.ListenUrl),
                "ListenUrl must be a valid HTTP loopback URL.")
            .Validate(o => OpenCodeAdapterOptions.IsValidUpstreamUrl(o.UpstreamBaseUrl),
                "UpstreamBaseUrl must be a valid HTTPS URL ending with '/'.")
            .Validate(o => CredentialService.IsValid(o.AdapterKey) && CredentialService.IsValid(o.UpstreamApiKey),
                "Invalid adapter or upstream key.")
            .ValidateOnStart();

        services.AddSingleton<LocalizationService>();
        services.AddSingleton<ConsoleSettingsService>();
        services.AddSingleton<LogBuffer>();
        services.AddSingleton<RequestLogFormatter>();
        services.AddSingleton<AdapterLogger>();
        services.AddSingleton<SessionResolver>();
        services.AddSingleton<MetricsCollector>();
        services.AddSingleton<OpenCodeProxyService>();
        AddProviderClient(services);
        AddConsole(services);
    }

    private static void ConfigureListener(WebApplicationBuilder builder)
    {
        var url = builder.Configuration["OpenCodeAdapter:ListenUrl"] ?? OpenCodeAdapterOptions.DefaultListenUrl;
        if (!OpenCodeAdapterOptions.IsValidListenUrl(url))
            throw new InvalidOperationException("ListenUrl must be a valid HTTP loopback URL.");

        var endpoint = new Uri(url);
        builder.WebHost.ConfigureKestrel(server =>
        {
            // Ignore extra listeners from ASPNETCORE_URLS and Kestrel:Endpoints.
            server.Configure(new ConfigurationBuilder().Build(), reloadOnChange: false);
            if (endpoint.Host == "localhost")
                server.ListenLocalhost(endpoint.Port);
            else
                server.Listen(IPAddress.Parse(endpoint.DnsSafeHost), endpoint.Port);
        });
    }

    private static void AddProviderClient(IServiceCollection services)
    {
        services.AddHttpClient(OpenCodeProxyService.HttpClientName, (sp, client) =>
        {
            var options = sp.GetRequiredService<IOptions<OpenCodeAdapterOptions>>().Value;
            client.BaseAddress = new Uri(options.UpstreamBaseUrl);
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.UpstreamApiKey);
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"OpenCodeGoAdapter/{AdapterVersion.Value}");
        })
        .RemoveAllLoggers()
        .ConfigurePrimaryHttpMessageHandler(sp =>
        {
            var options = sp.GetRequiredService<IOptions<OpenCodeAdapterOptions>>().Value;
            return new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(options.ConnectTimeoutSeconds),
                PooledConnectionLifetime = TimeSpan.FromMinutes(options.PooledConnectionLifetimeMinutes)
            };
        });
    }

    private static void AddConsole(IServiceCollection services)
    {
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
