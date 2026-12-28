using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using OpenCodeGoAdapter;

namespace Adapter.Server;

// Packaging probe only. No configuration files, production ports or provider credentials.
public static class BuildCheck
{
    public static async Task RunAsync()
    {
        var version = Assembly.GetEntryAssembly()!
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
        if (version != AdapterVersion.Value)
            throw new InvalidOperationException("Entry point and core versions differ.");

        foreach (var language in new[] { "ru", "en" })
        {
            using var stream = typeof(AdapterVersion).Assembly.GetManifestResourceStream($"Localization.{language}.json")
                ?? throw new InvalidDataException($"Missing {language} resources.");
            using var json = JsonDocument.Parse(stream);
            if (string.IsNullOrEmpty(json.RootElement.GetProperty("Application.Version").GetString()))
                throw new InvalidDataException($"Incomplete {language} resources.");
        }

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
            Args = []
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.Configure(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), false);
            server.Listen(IPAddress.Loopback, 0);
        });
        await using var app = builder.Build();
        app.MapGet("/health", (HttpContext context) => Results.Ok(new
        {
            version = AdapterVersion.Value,
            agent = context.Request.Headers.UserAgent.ToString()
        }));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await app.StartAsync(timeout.Token);
        try
        {
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
            client.DefaultRequestHeaders.UserAgent.ParseAdd(AdapterVersion.UserAgent);
            var result = await client.GetFromJsonAsync<JsonElement>(app.Urls.Single() + "/health", timeout.Token);
            if (result.GetProperty("version").GetString() != version ||
                result.GetProperty("agent").GetString() != $"OpenCodeGoAdapter/{version}")
                throw new InvalidDataException("HTTP version check failed.");
        }
        finally { await app.StopAsync(timeout.Token); }
    }
}
