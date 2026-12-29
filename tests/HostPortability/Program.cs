using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using OpenCodeGoAdapter;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.Proxy;

// Probe the real server lifecycle, not the CLI, desktop, or a user's data directory.
if (args.Contains("--require-linux-x64") &&
    !(OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64))
    throw new PlatformNotSupportedException("This check requires Linux x64.");

Console.WriteLine($"{RuntimeInformation.OSDescription}; {RuntimeInformation.ProcessArchitecture}; " +
    $"{RuntimeInformation.FrameworkDescription}; ASP.NET Core {typeof(WebApplication).Assembly.GetName().Version}");
var root = Directory.CreateTempSubdirectory("AdapterHostProbe-");
try
{
    var paths = new ApplicationPaths(root.FullName);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
    using var socket = new TcpListener(IPAddress.Loopback, 0);
    socket.Start();
    var url = $"http://127.0.0.1:{((IPEndPoint)socket.LocalEndpoint).Port}";
    socket.Stop();

    WebApplicationBuilder Builder()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Production", ContentRootPath = root.FullName, Args = []
        });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.Configuration["OpenCodeAdapter:ListenUrl"] = url;
        builder.Configuration["OpenCodeAdapter:UpstreamBaseUrl"] = "https://provider.invalid/v1/";
        return builder;
    }

    var provider = new FakeProvider();
    await using var server = new AdapterServer(Builder, services =>
    {
        services.AddSingleton(new CredentialService(new CredentialStore(paths), "probe-local", "probe-upstream"));
        services.AddHttpClient(OpenCodeProxyService.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => provider);
    }, dataPaths: paths);
    using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        { BaseAddress = new Uri(url) };
    var token = deadline.Token;
    var start = await server.StartAsync(token);
    Check(start.State == ServerState.Running, start.ErrorKey ?? start.State.ToString());
    await CheckHealth();
    using var rejected = await client.GetAsync("/v1/models", token);
    Check(rejected.StatusCode == HttpStatusCode.Unauthorized && provider.Calls == 0, "local authorization");
    client.DefaultRequestHeaders.Authorization = new("Bearer", "probe-local");
    using var models = await client.GetFromJsonAsync<JsonDocument>("/v1/models", token);
    Check(models?.RootElement.GetProperty("data")[0].GetProperty("id").GetString() == "probe" &&
        provider.Calls == 1, "models");
    Check((await server.RestartAsync(token)).State == ServerState.Running, "restart");
    client.DefaultRequestHeaders.Authorization = null;
    await CheckHealth();
    Check((await server.StopAsync(token)).State == ServerState.Stopped, "stop");
    Check(provider.Calls == 1, "unexpected provider call during restart or shutdown");
    Check(!File.Exists(paths.CredentialsPath) && !Directory.EnumerateFiles(root.FullName, "dpapi_*").Any(),
        "unexpected credential persistence");
    Console.WriteLine($"PASS {AdapterVersion.Value}: health, 401, models (one fake call), restart, stop");

    async Task CheckHealth()
    {
        using var health = await client.GetFromJsonAsync<JsonDocument>("/health", token);
        Check(health?.RootElement.GetProperty("status").GetString() == "ok" &&
            health.RootElement.GetProperty("version").GetString() == AdapterVersion.Value, "health");
    }
}
finally
{
    root.Delete(recursive: true);
}

static void Check(bool ok, string step)
{
    if (!ok) throw new InvalidOperationException($"Probe failed: {step}");
}

sealed class FakeProvider : HttpMessageHandler
{
    public int Calls { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Calls++;
        if (request.Method != HttpMethod.Get || request.RequestUri?.AbsoluteUri != "https://provider.invalid/v1/models" ||
            request.Headers.Authorization?.ToString() != "Bearer probe-upstream")
            throw new InvalidOperationException("Unexpected provider request.");
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { data = new[] { new { id = "probe" } } })
        });
    }
}
