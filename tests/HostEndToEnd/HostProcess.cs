extern alias remote;

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Connections;
using Host = remote::OpenCodeGoAdapter.Host;

namespace HostEndToEnd;

internal static class HostProcess
{
    // IPC carries public setup data, a device digest, fixture commands and counters.
    internal record Setup(string DeviceDigest, int ProviderPort, byte[] ProviderCertificate, RunMode Mode);
    internal record Ready(int Pid, int Port, byte[] Certificate);

    public static Process Start(string directory)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            WorkingDirectory = directory, CreateNoWindow = true
        };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(HostProcess).Assembly.Location);
        start.ArgumentList.Add("--host");
        start.Environment.Clear();
        foreach (var name in new[] { "SystemRoot", "TEMP", "TMP", "DOTNET_ROOT", "DOTNET_ROOT_X64" })
            if (Environment.GetEnvironmentVariable(name) is { } value) start.Environment[name] = value;
        return Process.Start(start) ?? throw new InvalidOperationException("Child startup failed.");
    }

    public static async Task StopAsync(Process child, int expectedConnections, CancellationToken token)
    {
        await child.StandardInput.WriteLineAsync("stop");
        var stopped = await child.StandardOutput.ReadLineAsync(token);
        await child.WaitForExitAsync(token);
        if (stopped != $"stopped {expectedConnections}" || child.ExitCode != 0)
            throw new InvalidOperationException("Unexpected relay count or Host exit.");
    }

    public static async Task RunAsync(CancellationToken token)
    {
        var setup = JsonSerializer.Deserialize<Setup>(await Console.In.ReadLineAsync(token) ?? "")!;
        using var provider = X509CertificateLoader.LoadCertificate(setup.ProviderCertificate);
        using var certificate = TestTls.Certificate(TestTls.Ingress);
        var port = TestTls.FreePort();
        var settings = new Host.HostSettings
        {
            ListenUrl = $"http://127.0.0.1:{port}",
            RequestTimeoutSeconds = setup.Mode switch
            {
                RunMode.HostFaults => 3,
                RunMode.LocalTimeout => 90,
                _ => 20
            },
            MaxConcurrentRequests = setup.Mode is RunMode.HostFaults or RunMode.Lifecycle or RunMode.Restart ? 1 : 32,
            Devices = [new Host.DeviceSettings
            {
                TokenSha256 = setup.DeviceDigest,
                Permissions = [
                    new() { Operation = "models", TargetUrl = TestTls.Base + "models" },
                    new() { Operation = "chat", TargetUrl = TestTls.Base + "chat/completions" }
                ]
            }]
        };
        var connections = 0;
        await using var app = Host.HostApplication.Build(settings, null, () =>
        {
            var handler = Host.ProviderConnection.CreateHandler();
            TestTls.Connect(handler, TestTls.Provider, setup.ProviderPort, provider,
                () => Interlocked.Increment(ref connections));
            return handler;
        });
        await app.StartAsync(token);

        // Test-only TLS terminator: move raw HTTP/1.1 bytes into the normal Host loopback listener.
        var builder = TestTls.Builder();
        ConnectionContext? active = null;
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, listener =>
        {
            listener.UseHttps(certificate);
            listener.Run(async connection =>
            {
                if (setup.Mode == RunMode.HostFaults) Interlocked.Exchange(ref active, connection);
                try { await TunnelAsync(connection, port, token); }
                finally { Interlocked.CompareExchange(ref active, null, connection); }
            });
        }));
        await using var ingress = builder.Build();
        await ingress.StartAsync(token);
        var ready = new Ready(Environment.ProcessId, new Uri(ingress.Urls.Single()).Port, certificate.RawData);
        await Console.Out.WriteLineAsync(JsonSerializer.Serialize(ready));
        while (await Console.In.ReadLineAsync(token) is { } command)
        {
            if (command == "stop") break;
            if (command == "stop-host" && setup.Mode == RunMode.Lifecycle)
            {
                // Leave TLS running until the parent observes both downstream and upstream closure.
                await app.StopAsync(token);
                await Console.Out.WriteLineAsync("host stopped");
                continue;
            }
            // Only the serial fault suite can cut its current TLS transport. Do not stop Host.
            if (command != "cut" || Volatile.Read(ref active) is not { } connection)
                throw new InvalidOperationException("Unexpected test ingress command.");
            connection.Abort();
        }
        await ingress.StopAsync(token);
        if (!app.Lifetime.ApplicationStopped.IsCancellationRequested) await app.StopAsync(token);
        await Console.Out.WriteLineAsync($"stopped {Volatile.Read(ref connections)}");
    }

    private static async Task TunnelAsync(ConnectionContext connection, int port, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(connection.ConnectionClosed, token);
        using var tcp = new TcpClient { NoDelay = true };
        await tcp.ConnectAsync(IPAddress.Loopback, port, lifetime.Token);
        await using var stream = tcp.GetStream();
        var send = connection.Transport.Input.CopyToAsync(stream, lifetime.Token);
        var receive = stream.CopyToAsync(connection.Transport.Output.AsStream(leaveOpen: true), lifetime.Token);
        await Task.WhenAny(send, receive);
        lifetime.Cancel();
        try { await Task.WhenAll(send, receive); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }
}
