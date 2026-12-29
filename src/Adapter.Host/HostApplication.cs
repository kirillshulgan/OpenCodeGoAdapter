namespace OpenCodeGoAdapter.Host;

public static class HostApplication
{
    public static WebApplication Build(HostSettings settings) => Build(settings, null);

    internal static WebApplication Build(HostSettings settings, HostEndpoints.ForwardOnce? forward,
        Func<HttpMessageHandler>? handlerFactory = null)
    {
        var endpoint = settings.Validate(out var access);
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            Args = [], ContentRootPath = AppContext.BaseDirectory, EnvironmentName = Environments.Production
        });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.Logging.ClearProviders();
        builder.Host.UseConsoleLifetime(options => options.SuppressStatusMessages = true);
        builder.Host.ConfigureHostOptions(options =>
            options.ShutdownTimeout = TimeSpan.FromSeconds(settings.ShutdownTimeoutSeconds));
        builder.WebHost.UseKestrelCore().UseSockets();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = HostEndpoints.MaxBodyBytes;
            options.Listen(endpoint);
        });

        builder.Services.AddSingleton(sp => new ProviderRelay(settings,
            handlerFactory?.Invoke() ?? ProviderConnection.CreateHandler(),
            sp.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping));
        var app = builder.Build();
        forward ??= app.Services.GetRequiredService<ProviderRelay>().ForwardAsync;
        app.Run(new HostEndpoints(access, forward).HandleAsync);
        return app;
    }

    public static async Task RunAsync(HostSettings settings, TextWriter output, CancellationToken token)
    {
        await using var app = Build(settings);
        await app.StartAsync(token);
        await output.WriteLineAsync($"AdapterHost {AdapterVersion.Value} listening on {settings.ListenUrl}");
        await app.WaitForShutdownAsync(token);
        await output.WriteLineAsync("AdapterHost stopped.");
    }
}
