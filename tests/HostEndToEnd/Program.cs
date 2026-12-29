using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using HostEndToEnd;
using static HostEndToEnd.Scenario;

var mode = args switch
{
    [] => RunMode.Normal,
    ["--route-switch"] => RunMode.RouteSwitch,
    ["--host"] => RunMode.Child,
    _ => throw new ArgumentException("Use --route-switch or no arguments.")
};
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
var token = deadline.Token;
if (mode == RunMode.Child)
{
    await HostProcess.RunAsync(token);
    return;
}
if (!OperatingSystem.IsWindows())
    throw new PlatformNotSupportedException("The local adapter fixture requires Windows DPAPI.");

// AddAdapterCore also reads these two overrides directly, outside IConfiguration.
Environment.SetEnvironmentVariable("OpenCodeAdapter__AdapterKey", null, EnvironmentVariableTarget.Process);
Environment.SetEnvironmentVariable("OpenCodeAdapter__UpstreamApiKey", null, EnvironmentVariableTarget.Process);
var root = Directory.CreateTempSubdirectory("AdapterE2E-");
try
{
    using var cert = TestTls.Certificate(TestTls.Provider);
    var builder = TestTls.Builder();
    builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.UseHttps(cert)));
    await using var origin = builder.Build();
    var provider = new TestProvider();
    var device = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    var digest = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(device)));
    using var child = HostProcess.Start(root.CreateSubdirectory("host").FullName);
    try
    {
        var lifecycle = mode is RunMode.RouteSwitch
            ? new LifecycleScenario(child, provider, mode) : null;
        if (lifecycle != null) origin.Run(lifecycle.HandleAsync);
        else origin.Run(provider.HandleAsync);
        await origin.StartAsync(token);
        var port = new Uri(origin.Urls.Single()).Port;
        var setup = new HostProcess.Setup(digest, port, cert.RawData);
        await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(setup));
        var line = await child.StandardOutput.ReadLineAsync(token);
        var ready = JsonSerializer.Deserialize<HostProcess.Ready>(line ?? throw new IOException("Host exited."))!;
        Check(ready.Pid == child.Id && ready.Pid != Environment.ProcessId, "separate Host process");
        Console.WriteLine($"Adapter PID {Environment.ProcessId}, Host PID {ready.Pid}");
        using var ingress = X509CertificateLoader.LoadCertificate(ready.Certificate);
        var scenario = new Scenario(provider, port, cert, ready.Port, ingress);
        await scenario.RunAsync(root.CreateSubdirectory("adapter").FullName, device, lifecycle, token);
        await child.StandardInput.WriteLineAsync("stop");
        var stopped = await child.StandardOutput.ReadLineAsync(token);
        await child.WaitForExitAsync(token);
        Check(stopped == (mode == RunMode.RouteSwitch ? "stopped 2" : "stopped 6") && child.ExitCode == 0 && provider.Calls == (mode == RunMode.Normal ? 7 : 0), "Host relay count and exit");
    }
    finally
    {
        provider.Resume.TrySetResult();
        if (!child.HasExited)
        {
            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
        }
    }
    await origin.StopAsync(token);
}
finally { root.Delete(recursive: true); }
Console.WriteLine(mode == RunMode.Normal
    ? "PASS HostEndToEnd: 6 relayed + 1 direct provider requests; 5 completed chats; clean shutdown."
    : $"PASS HostEndToEnd {mode}: no replay or direct fallback; clean shutdown.");

internal enum RunMode { Normal, RouteSwitch, Child }
