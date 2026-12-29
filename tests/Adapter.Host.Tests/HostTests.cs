using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenCodeGoAdapter;
using OpenCodeGoAdapter.Host;

namespace Adapter.Host.Tests;

public sealed partial class HostTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("AdapterHostTests-");
    private string Config => Path.Combine(_root.FullName, "host.json");
    private static string Url(int port) => $"http://127.0.0.1:{port}";

    private static TcpListener Listen(int port = 0)
    {
        var listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
        listener.Start();
        return listener;
    }

    private static int FreePort()
    {
        using var listener = Listen();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [Fact]
    public void DefaultsAreLocalAndHostHasNoAdapterDependencies()
    {
        var settings = new HostSettings();
        Assert.Equal(new IPEndPoint(IPAddress.Loopback, 5160), settings.Validate());
        Assert.Equal(10, settings.ShutdownTimeoutSeconds);
        Assert.Equal(new IPEndPoint(IPAddress.IPv6Loopback, 9000),
            new HostSettings { ListenUrl = "http://[::1]:9000" }.Validate());
        var assembly = typeof(HostApplication).Assembly;
        Assert.Equal("AdapterHost", assembly.GetName().Name);
        Assert.NotNull(assembly.EntryPoint);
        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), name =>
            name.Name!.StartsWith("Adapter", StringComparison.Ordinal) ||
            name.Name is "Spectre.Console" or "PresentationFramework" or "System.Security.Cryptography.ProtectedData");
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{broken")]
    [InlineData("""{"ListenUrl":null}""")]
    [InlineData("""{"ListenUrl":"http://0.0.0.0:5160"}""")]
    [InlineData("""{"ListenUrl":"http://[::]:5160"}""")]
    [InlineData("""{"ListenUrl":"http://127.0.0.1:0"}""")]
    [InlineData("""{"ListenUrl":"http://127.0.0.1:65536"}""")]
    [InlineData("""{"ListenUrl":"http://127.0.0.1:80/host"}""")]
    [InlineData("""{"ListenUrl":"http://127.1:5160"}""")]
    [InlineData("""{"ListenUrl":"http://127.0.0.1:5160/../"}""")]
    [InlineData("""{"ListenUrl":"http://127.0.0.1:80;http://*:9000"}""")]
    [InlineData("""{"ListenUrl":"https://127.0.0.1:5160"}""")]
    [InlineData("""{"ShutdownTimeoutSeconds":0}""")]
    [InlineData("""{"ShutdownTimeoutSeconds":121}""")]
    [InlineData("""{"RequestTimeoutSeconds":0}""")]
    [InlineData("""{"RequestTimeoutSeconds":3601}""")]
    [InlineData("""{"MaxConcurrentRequests":0}""")]
    [InlineData("""{"MaxConcurrentRequests":1025}""")]
    [InlineData("""{"ShutdownTimeoutSeconds":15,"ShutdownTimeoutSeconds":20}""")]
    [InlineData("""{"UpstreamApiKey":"synthetic-marker"}""")]
    [InlineData("""{"Devices":null}""")]
    [InlineData("""{"Devices":[{"Token":"synthetic-marker","Permissions":[]}]}""")]
    [InlineData("""{"Devices":[{"Permissions":[]}]}""")]
    [InlineData("""{"Kestrel":{"Endpoints":{}}}""")]
    public void InvalidFileNeverFallsBackToDefaults(string json)
    {
        File.WriteAllText(Config, json);
        var error = Record.Exception(() => HostSettings.Load(["--config", Config]));
        Assert.True(error is JsonException or InvalidDataException);
    }

    [Fact]
    public async Task OneListenerNoLocalRoutesOrFilesAndNoDeviceAccessByDefault()
    {
        var port = FreePort();
        var url = Url(port);
        File.WriteAllText(Config, JsonSerializer.Serialize(new HostSettings
            { ListenUrl = url, ShutdownTimeoutSeconds = 4 }));
        var settings = HostSettings.Load(["--config", Config]);
        await using var app = HostApplication.Build(settings);
        Assert.Equal(TimeSpan.FromSeconds(4),
            app.Services.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await app.StartAsync(timeout.Token);
        Assert.Equal(url, Assert.Single(app.Urls));
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
            { BaseAddress = new Uri(url) };
        foreach (var path in new[] { "/health", "/v1/models", "/host/v1/missing" })
        {
            using var response = await client.GetAsync(path, timeout.Token);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Empty(response.Headers.Server);
            Assert.Empty(await response.Content.ReadAsByteArrayAsync(timeout.Token));
        }
        using var chat = await client.PostAsync("/host/v1/chat/completions", new StringContent("{}"), timeout.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, chat.StatusCode);
        using var status = Request("GET", "/host/v1/status", Token());
        using var denied = await client.SendAsync(status, timeout.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        await app.StopAsync(timeout.Token);
        using var reused = Listen(port);
        Assert.Single(_root.GetFileSystemInfos());
    }

    [Fact]
    public async Task CancellationStopsLifetimeAndReleasesPortForRestart()
    {
        var port = FreePort();
        for (var i = 0; i < 2; i++)
        {
            using var stop = new CancellationTokenSource();
            using var output = new StartupWriter();
            var run = HostApplication.RunAsync(new HostSettings { ListenUrl = Url(port) }, output, stop.Token);
            try
            {
                await Task.WhenAny(output.Started.Task, run).WaitAsync(TimeSpan.FromSeconds(10));
                if (run.IsCompleted) await run;
                Assert.True(output.Started.Task.IsCompletedSuccessfully);
            }
            finally
            {
                stop.Cancel();
                await run.WaitAsync(TimeSpan.FromSeconds(15));
            }
            Assert.Contains("AdapterHost stopped.", output.ToString());
            using var reused = Listen(port);
        }
    }

    private sealed class StartupWriter : StringWriter
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override Task WriteLineAsync(string? value)
        {
            var result = base.WriteLineAsync(value);
            if (value?.Contains("listening on") == true) Started.TrySetResult();
            return result;
        }
    }

    private Process Start(params string[] args)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, WorkingDirectory = _root.FullName,
            RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        info.ArgumentList.Add(typeof(HostApplication).Assembly.Location);
        foreach (var arg in args) info.ArgumentList.Add(arg);
        info.Environment["ADAPTERHOST_CONFIG"] = Config;
        info.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:1";
        info.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        info.Environment["Kestrel__Endpoints__Other__Url"] = "invalid-url";
        info.Environment["OpenCodeAdapter__ListenUrl"] = "not-a-listener";
        info.Environment["OpenCodeAdapter__UpstreamApiKey"] = "synthetic-marker";
        return Process.Start(info)!;
    }

    [Fact]
    public async Task StandaloneHostIgnoresLocalFilesAndEnvironmentAndRejectsPortConflict()
    {
        var port = FreePort();
        foreach (var name in new[] { "profiles.json", "credentials.json", "settings.json", "appsettings.json" })
            File.WriteAllText(Path.Combine(_root.FullName, name), "{broken");
        File.WriteAllText(Config, JsonSerializer.Serialize(new HostSettings { ListenUrl = Url(port) }));
        using var process = Start();
        try
        {
            var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal($"AdapterHost {AdapterVersion.Value} listening on {Url(port)}", line);
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false })
                { Timeout = TimeSpan.FromSeconds(5) };
            using var response = await client.GetAsync(Url(port) + "/host/v1/status?synthetic-marker");
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            using var duplicate = Start("--config", Config);
            await CheckExit(duplicate, 1);
            if (OperatingSystem.IsLinux())
            {
                using var signal = Process.Start("kill", $"-TERM {process.Id}")!;
                await signal.WaitForExitAsync();
                Assert.Equal(0, signal.ExitCode);
                await CheckExit(process, 0);
            }
        }
        finally
        {
            if (!process.HasExited) process.Kill(true);
            await process.WaitForExitAsync();
        }
        Assert.Equal(5, _root.GetFileSystemInfos().Length);
        using var reused = Listen(port);
    }

    [Fact]
    public async Task ExplicitConfigOverridesEnvironmentAndErrorsDoNotEchoInput()
    {
        File.WriteAllText(Config, """{"UpstreamApiKey":"synthetic-marker"}""");
        using var invalid = Start();
        await CheckExit(invalid, 2);
        using var args = Start("--urls", "synthetic-marker");
        await CheckExit(args, 2);
        using var version = Start("--version");
        Assert.Equal(AdapterVersion.Value, await version.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)));
        await CheckExit(version, 0);
        using var busy = Listen();
        var file = Path.Combine(_root.FullName, "custom host.json");
        File.WriteAllText(file, JsonSerializer.Serialize(new HostSettings
            { ListenUrl = Url(((IPEndPoint)busy.LocalEndpoint).Port) }));
        using var conflict = Start("--config", file);
        await CheckExit(conflict, 1);
    }

    private static async Task CheckExit(Process process, int code)
    {
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(code, process.ExitCode);
            Assert.DoesNotContain("synthetic-marker", await process.StandardError.ReadToEndAsync());
            Assert.DoesNotContain("synthetic-marker", await process.StandardOutput.ReadToEndAsync());
        }
        finally
        {
            if (!process.HasExited) process.Kill(true);
        }
    }

    public void Dispose() => _root.Delete(true);
}
