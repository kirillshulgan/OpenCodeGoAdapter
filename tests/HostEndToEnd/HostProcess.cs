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
    // IPC carries only a digest, public certificates, port numbers and counters.
    internal record Setup(string DeviceDigest, int ProviderPort, byte[] ProviderCertificate);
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

    public static async Task RunAsync(CancellationToken token)
    {
        var setup = JsonSerializer.Deserialize<Setup>(await Console.In.ReadLineAsync(token) ?? "")!;
        using var provider = X509CertificateLoader.LoadCertificate(setup.ProviderCertificate);
        using var certificate = TestTls.Certificate(TestTls.Ingress);
        var port = TestTls.FreePort();
        var settings = new Host.HostSettings
        {
            ListenUrl = $"http://127.0.0.1:{port}", RequestTimeoutSeconds = 20,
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
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, listener =>
        {
            listener.UseHttps(certificate);
            listener.Run(connection => TunnelAsync(connection, port, token));
        }));
        await using var ingress = builder.Build();
        await ingress.StartAsync(token);
        var ready = new Ready(Environment.ProcessId, new Uri(ingress.Urls.Single()).Port, certificate.RawData);
        await Console.Out.WriteLineAsync(JsonSerializer.Serialize(ready));
        if (await Console.In.ReadLineAsync(token) != "stop") return;
        await ingress.StopAsync(token);
        await app.StopAsync(token);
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
