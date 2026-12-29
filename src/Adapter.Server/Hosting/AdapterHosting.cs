using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Localization;
using OpenCodeGoAdapter.Logging;
using OpenCodeGoAdapter.Metrics;
using OpenCodeGoAdapter.Proxy;
using OpenCodeGoAdapter.Sessions;
using System.Net;

namespace OpenCodeGoAdapter.Hosting;

public static class AdapterHosting
{
    public static ApplicationPaths GetDataPaths(this WebApplicationBuilder builder)
    {
        if (builder.Configuration["data-directory"] is not { } directory)
            return ApplicationPaths.ForCurrentUser();

        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        return new ApplicationPaths(directory);
    }

    public static void AddAdapterCore(this IServiceCollection services, ApplicationPaths paths)
    {
        var credentials = new CredentialService(new CredentialStore(paths),
            Environment.GetEnvironmentVariable("OpenCodeAdapter__AdapterKey"),
            Environment.GetEnvironmentVariable("OpenCodeAdapter__UpstreamApiKey"));

        services.AddSingleton(paths);
        services.AddSingleton<ProfileStore>();
        services.AddSingleton<HostConnectionStore>();
        services.AddSingleton<ProfileManager>();
        services.AddSingleton(credentials);
        services.TryAddSingleton<LocalizationService>();
        services.TryAddSingleton<ConsoleSettingsService>();
        services.TryAddSingleton<LogBuffer>();
        services.AddSingleton<RequestLogFormatter>();
        services.AddSingleton<AdapterLogger>();
        services.TryAddSingleton<MetricsCollector>();
    }

    public static void AddAdapterServer(this WebApplicationBuilder builder, AdapterProfile[] profiles)
    {
        var services = builder.Services;
        services.AddSingleton(profiles);
        ConfigureListener(builder, profiles);
        builder.Logging.ClearProviders();
        services.AddOptions<OpenCodeAdapterOptions>()
            .BindConfiguration(OpenCodeAdapterOptions.SectionName)
            .PostConfigure<CredentialService>((options, credentials) =>
            {
                options.UseProfiles(profiles);
                if (profiles.Length == 0)
                    options.UseCredentials(credentials);
                else
                {
                    options.AdapterKey = profiles[0].LocalKey;
                    options.UpstreamApiKey = profiles[0].Keys[0].Secret;
                }
            })
            .ValidateDataAnnotations()
            .Validate(o => OpenCodeAdapterOptions.IsValidListenUrl(o.ListenUrl),
                "ListenUrl must be a valid HTTP loopback URL.")
            .Validate(o => OpenCodeAdapterOptions.IsValidUpstreamUrl(o.UpstreamBaseUrl),
                "UpstreamBaseUrl must be a valid HTTPS URL ending with '/'.")
            .Validate(o => CredentialService.IsValidPair(o.AdapterKey, o.UpstreamApiKey),
                "Invalid adapter or upstream key.")
            .ValidateOnStart();

        services.AddSingleton<SessionResolver>();
        services.AddSingleton<IUpstreamTransport, DirectTransport>();
        services.AddSingleton<IProviderChecks, ProviderChecks>();
        services.AddSingleton<OpenCodeProxyService>();
        services.AddSingleton<HostConnectionService>();
        services.AddSingleton<RouteOverview>();
        services.AddHttpClient(HostConnectionService.HttpClientName, client =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.DefaultRequestHeaders.UserAgent.ParseAdd(AdapterVersion.UserAgent);
        })
        .RemoveAllLoggers()
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.None,
            ActivityHeadersPropagator = null,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            MaxResponseDrainSize = 0,
            // Do not replay a request on a stale pooled connection.
            PooledConnectionLifetime = TimeSpan.Zero
        });
        AddProviderClient(services);
    }

    public static void MapAdapter(this WebApplication app)
    {
        app.UseProfileRoutes();
        app.UseRouting();
        app.UseMiddleware<AuthenticationMiddleware>();
        app.MapProxyEndpoints();
    }

    private static void ConfigureListener(WebApplicationBuilder builder, AdapterProfile[] profiles)
    {
        var url = builder.Configuration["OpenCodeAdapter:ListenUrl"] ?? OpenCodeAdapterOptions.DefaultListenUrl;
        if (!OpenCodeAdapterOptions.IsValidListenUrl(url))
            throw new InvalidOperationException("ListenUrl must be a valid HTTP loopback URL.");

        var endpoints = profiles.Length == 0 ? new[] { new Uri(url) } :
            profiles.Where(p => p.Settings.Enabled).Select(p => p.Address).DistinctBy(u => (u.Host, u.Port));
        builder.WebHost.ConfigureKestrel(server =>
        {
            // Ignore extra listeners from ASPNETCORE_URLS and Kestrel:Endpoints.
            server.Configure(new ConfigurationBuilder().Build(), reloadOnChange: false);
            foreach (var endpoint in endpoints)
            {
                if (endpoint.Host == "localhost")
                    server.ListenLocalhost(endpoint.Port);
                else
                    server.Listen(IPAddress.Parse(endpoint.DnsSafeHost), endpoint.Port);
            }
        });
    }

    private static void AddProviderClient(IServiceCollection services)
    {
        services.AddHttpClient(DirectTransport.HttpClientName, (sp, client) =>
        {
            var options = sp.GetRequiredService<IOptions<OpenCodeAdapterOptions>>().Value;
            client.BaseAddress = new Uri(options.UpstreamBaseUrl);
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.DefaultRequestHeaders.UserAgent.ParseAdd(AdapterVersion.UserAgent);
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
}
