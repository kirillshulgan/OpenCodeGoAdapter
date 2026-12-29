extern alias remote;

using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Host = remote::OpenCodeGoAdapter.Host;
using static HostEndToEnd.Scenario;

namespace HostEndToEnd;

// Only used by the disposable override. Never included in the Host build context.
internal static class ComposeProvider
{
    internal const string Target = TestTls.Base + "chat/completions";
    internal static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(value)));

    public static async Task RunAsync()
    {
        var settings = Host.HostSettings.Load(["--config", "/run/secrets/adapterhost.json"]);
        using var tls = TestTls.Certificate(TestTls.Provider);
        var builder = TestTls.Builder();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.UseHttps(tls)));
        await using var provider = builder.Build();
        int calls = 0, connections = 0;
        string[] steps = ["stream", "error", "cancel", "shutdown"];
        provider.Run(async context =>
        {
            var n = Interlocked.Increment(ref calls);
            var request = context.Request;
            var aborted = context.RequestAborted;
            var authentication = request.Headers.Authorization.ToString();
            using var doc = await JsonDocument.ParseAsync(request.Body, cancellationToken: aborted);
            var body = doc.RootElement;
            Check(n <= steps.Length && n == Volatile.Read(ref connections) &&
                request.IsHttps && request.Method == "POST" && request.Host.Host == TestTls.Provider &&
                request.Path == "/test/v1/chat/completions" && !request.QueryString.HasValue &&
                !request.Headers.Keys.Any(k => k.StartsWith("X-Adapter-", StringComparison.OrdinalIgnoreCase)) &&
                authentication.StartsWith("Bearer ", StringComparison.Ordinal) &&
                Hash(authentication[7..]) == body.GetProperty("proof").GetString() &&
                body.GetProperty("model").GetString() == steps[n - 1] && body.GetProperty("stream").GetBoolean(),
                "Unexpected provider request");

            var response = context.Response;
            if (n == 2)
            {
                response.StatusCode = 503;
                await response.WriteAsync("test unavailable", aborted);
                return;
            }
            response.ContentType = "text/event-stream";
            await response.Body.WriteAsync(TestProvider.Events.AsMemory(0, TestProvider.Split), aborted);
            await response.Body.FlushAsync(aborted);
            if (n == 1)
            {
                // No tail is produced until the client has read the exact prefix through Nginx.
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(aborted);
                wait.CancelAfter(TimeSpan.FromSeconds(20));
                while (!File.Exists("/tmp/release")) await Task.Delay(40, wait.Token);
                File.Delete("/tmp/release");
                await response.Body.WriteAsync(TestProvider.Events.AsMemory(TestProvider.Split), aborted);
                return;
            }
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = aborted.Register(() => closed.TrySetResult());
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Console.WriteLine($"PASS provider closed {steps[n - 1]}");
        });
        await provider.StartAsync();
        var port = new Uri(provider.Urls.Single()).Port;
        await using var host = Host.HostApplication.Build(settings, null, () =>
        {
            var handler = Host.ProviderConnection.CreateHandler();
            TestTls.Connect(handler, TestTls.Provider, port, tls, () => Interlocked.Increment(ref connections));
            return handler;
        });
        await host.StartAsync();
        await host.WaitForShutdownAsync();
        await provider.StopAsync();
        Console.WriteLine($"Fixture stopped: {calls} calls, {connections} connections");
    }
}
