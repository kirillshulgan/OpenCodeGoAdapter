using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using Adapter.Desktop;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.Proxy;
using Item = Adapter.Desktop.TrayIcon.Item;

internal sealed partial class Checks
{
    private static readonly byte[] FirstEvent = "data: {\"choices\":[{\"delta\":{\"content\":\"test\"}}]}\n\n"u8.ToArray();

    // Never produce a second event or [DONE]. Only cancellation by the host can release this read.
    private sealed class OpenSse() : MemoryStream(FirstEvent, writable: false)
    {
        internal readonly TaskCompletionSource Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (Position < Length) return Read(buffer.Span);
            Waiting.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                Cancelled.TrySetResult();
                throw;
            }
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
    }

    private sealed class SseProvider(OpenSse stream) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var content = new StreamContent(stream);
            content.Headers.ContentType = new("text/event-stream");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private async Task ExerciseBackgroundAsync(string directory, string url, bool coordinated)
    {
        var paths = new ApplicationPaths(directory);
        var address = new Uri(url);
        Check(!Directory.Exists(directory) && address.Host == "127.0.0.1" && address.Scheme == "http",
            "Background checks require a fresh directory and loopback");
        using var owner = new ApplicationInstance(() => paths);
        Check(owner.ExitCode == 0, "Background ownership");
        var preferences = new DesktopPreferences(paths);
        await preferences.SaveAsync(closeToTray: true, minimizeToTray: true, startInTray: true);
        var hosts = 0;
        OpenSse? pending = null;
        await using var server = new AdapterServer(() =>
        {
            Interlocked.Increment(ref hosts);
            return WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = ["--OpenCodeAdapter:ListenUrl", url, "--OpenCodeAdapter:UpstreamBaseUrl", "https://mock.invalid/v1/"],
                ContentRootPath = directory
            });
        }, services =>
        {
            services.AddSingleton(new CredentialService(new CredentialStore(paths), "test-local", "test-provider"));
            services.AddHttpClient(OpenCodeProxyService.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => new SseProvider(pending!));
        }, dataPaths: paths);
        using var model = new DesktopViewModel(server, preferences, paths, Dispatcher);
        var window = new MainWindow(model)
        {
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000, Top = -10000
        };
        MainWindow = window;
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        var tray = new TrayProbe(window);
        await tray.StartHiddenAsync();
        Check(model.Running && model.CloseToTray && hosts == 1, "Hidden startup failed");
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = address };
        var metrics = server.Metrics!;
        var limit = TimeSpan.FromSeconds(5);
        foreach (var command in new[] { Item.Restart, Item.Exit })
        {
            using var source = new OpenSse();
            pending = source;
            using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
            {
                Content = new StringContent("""{"model":"demo","stream":true,"messages":[]}""", Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new("Bearer", "test-local");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).WaitAsync(limit);
            Check(response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/event-stream",
                "Not an SSE response");
            await using var reader = await response.Content.ReadAsStreamAsync();
            var bytes = new byte[FirstEvent.Length];
            await reader.ReadExactlyAsync(bytes).AsTask().WaitAsync(limit);
            await source.Waiting.Task.WaitAsync(limit);
            Check(bytes.SequenceEqual(FirstEvent), "SSE event modified");
            var tail = reader.ReadAsync(new byte[1].AsMemory()).AsTask();
            if (command == Item.Restart && coordinated)
            {
                // Test-Stage4 starts a second, ordinary Desktop while this first event is in flight.
                Console.WriteLine("BACKGROUND_READY");
                await Console.Out.FlushAsync();
                var signal = await Task.Run(Console.ReadLine).WaitAsync(TimeSpan.FromSeconds(40));
                Check(signal == "continue", "Missing manual-launch checkpoint");
            }
            using (var contender = new ApplicationInstance(() => paths))
                Check(contender.ExitCode == ApplicationInstance.AlreadyRunning, "Lost directory during SSE");
            using var health = await client.GetAsync("/health").WaitAsync(limit);
            Check(health.IsSuccessStatusCode && !tail.IsCompleted && !source.Cancelled.Task.IsCompleted &&
                metrics.GetStatistics().ActiveRequests == 1, "Stream ended before tray action");
            var elapsed = Stopwatch.StartNew();
            tray.ChooseWhileHidden(command);
            await Dispatcher.Yield(DispatcherPriority.Background);
            if (command == Item.Restart) await model.ControlCommand.ExecutionTask!.WaitAsync(limit);
            else await closed.Task.WaitAsync(limit);
            await source.Cancelled.Task.WaitAsync(limit);
            try { Check(await tail.WaitAsync(limit) == 0, "Unexpected data after SSE cancellation"); }
            catch (IOException) { /* Kestrel aborted the started response. */ }
            var count = command == Item.Restart ? 1 : 2;
            var stats = metrics.GetStatistics();
            Check(stats.TotalRequests == count && stats.ActiveRequests == 0 && stats.CancelledRequests == count &&
                stats.TimedOutRequests == 0 && hosts == 2, "SSE accounting or unexpected host count");
            if (command == Item.Restart)
            {
                var snapshot = metrics.GetRecentRequests().Single();
                Check(snapshot is { IsStreaming: true, IsCancelled: true, IsStreamAborted: true } &&
                    snapshot.ResponseBytes == FirstEvent.Length, "SSE interruption metrics");
                using var restarted = await client.GetAsync("/health").WaitAsync(limit);
                Check(restarted.IsSuccessStatusCode && model.Running && !window.IsVisible, "Hidden restart failed");
            }
            else
            {
                tray.VerifyRemoved();
                Check(server.Snapshot.State == ServerState.Stopped, "Server still running after Exit");
                using var probe = new TcpListener(IPAddress.Loopback, address.Port);
                probe.Start();
            }
            Console.WriteLine($"Background SSE {command}: {elapsed.ElapsedMilliseconds} ms, active=0, cancelled={count}, no extra bytes");
        }
    }
}
