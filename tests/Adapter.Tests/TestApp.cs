global using System.Text;
global using System.Text.Json;
global using Microsoft.AspNetCore.Builder;
global using Microsoft.AspNetCore.Hosting;
global using Microsoft.AspNetCore.Http;
global using Microsoft.Extensions.DependencyInjection;
global using Microsoft.Extensions.Logging;
global using OpenCodeGoAdapter.Configuration;
global using OpenCodeGoAdapter.Localization;
global using OpenCodeGoAdapter.Logging;
global using OpenCodeGoAdapter.Metrics;
global using OpenCodeGoAdapter.Proxy;
global using OpenCodeGoAdapter.Sessions;
using OpenCodeGoAdapter.UI;

namespace Adapter.Tests;

public abstract class TestApp : IAsyncLifetime
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("AdapterTests-");
    protected WebApplication App { get; }
    protected T Get<T>() where T : notnull => App.Services.GetRequiredService<T>();
    protected ConsoleSettingsService Settings => Get<ConsoleSettingsService>();
    protected MetricsCollector Metrics => Get<MetricsCollector>();

    protected static WebApplicationBuilder LocalBuilder(string root)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = root,
            EnvironmentName = "Production"
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(System.Net.IPAddress.Loopback, 0));
        return builder;
    }

    protected TestApp()
    {
        var builder = LocalBuilder(_root.FullName);
        var services = builder.Services;
        services.Configure<OpenCodeAdapterOptions>(o =>
        {
            o.AdapterKey = "test-local-key";
            o.UpstreamApiKey = "test-provider-key";
            o.RequestTimeoutMinutes = 1;
        });
        services.AddSingleton<LocalizationService>();
        services.AddSingleton<ConsoleSettingsService>();
        services.AddSingleton<ConsoleUiState>();
        services.AddSingleton<LogBuffer>();
        services.AddSingleton<AdapterLogger>();
        services.AddSingleton<RequestLogFormatter>();
        services.AddSingleton<SessionResolver>();
        services.AddSingleton<MetricsCollector>();
        services.AddSingleton<OpenCodeProxyService>();
        services.AddHttpClient(OpenCodeProxyService.HttpClientName, client =>
        {
            client.BaseAddress = ProviderAddress ?? throw new InvalidOperationException("Provider not started");
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.DefaultRequestHeaders.Authorization = new("Bearer",
                Get<Microsoft.Extensions.Options.IOptions<OpenCodeAdapterOptions>>().Value.UpstreamApiKey);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            UseProxy = false, AllowAutoRedirect = false, UseCookies = false
        }).RemoveAllLoggers();
        App = builder.Build();
    }

    protected Uri? ProviderAddress { get; set; }
    public virtual Task InitializeAsync() => Task.CompletedTask;

    public virtual async Task DisposeAsync()
    {
        await App.DisposeAsync();
        _root.Delete(recursive: true);
    }

    protected static SessionResolutionResult Session(string id) => new()
    {
        SessionId = id,
        ResolutionMethod = SessionResolutionMethodEnum.ConversationAnchor
    };
}
