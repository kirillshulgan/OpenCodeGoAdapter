using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Windows;
using Adapter.Desktop;
using HostEndToEnd;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.Proxy;
using Item = Adapter.Desktop.TrayIcon.Item;

internal sealed partial class Checks
{
    private enum StartupHost { Offline, Missing, LostToken }

    private async Task ExerciseOfflineStartupAsync(string root)
    {
        using var certificate = TestTls.Certificate(TestTls.Ingress);
        foreach (var state in Enum.GetValues<StartupHost>())
        {
            var paths = new ApplicationPaths(Path.Combine(root, "Startup-" + state));
            using var owner = new ApplicationInstance(() => paths);
            Check(owner.ExitCode == 0, "Offline startup ownership");
            var url = $"http://127.0.0.1:{TestTls.FreePort()}";
            var pending = new Dictionary<string, string>();
            ProfileSettings Profile(string id, RouteMode route) => new()
            {
                Id = id, Url = $"{url}/{id}/v1", UpstreamBaseUrl = $"https://provider.invalid/{id}/v1/",
                RouteMode = route, Compatibility = ClientMode.Copilot,
                LocalKeyEnv = ProfileStore.AddSecret(pending, id + "-test-local"),
                KeyEnvs = [ProfileStore.AddSecret(pending, id + "-test-provider")]
            };
            var profiles = new ProfileStore(paths).Save([Profile("remote", RouteMode.AdapterHost),
                Profile("local", RouteMode.Direct)], pending);
            var device = new string('c', 64);
            var saved = HostConnection.Create("https://" + TestTls.Ingress, device);
            if (state != StartupHost.Missing)
                new HostConnectionStore(paths).Save(saved, null, default);
            if (state == StartupHost.LostToken)
            {
                var blob = Path.Combine(paths.DirectoryPath, $"dpapi_host_{saved.Revision:N}.bin");
                File.Move(blob, blob + ".unavailable");
            }
            await new DesktopPreferences(paths).SaveAsync(startInTray: true);

            // Reserve an unused port without listening. The first POST must fail at TCP connect.
            using var offline = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            offline.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            var port = ((IPEndPoint)offline.LocalEndPoint!).Port;
            var connections = 0;
            var directCalls = 0;
            var received = 0;
            var launches = 0;
            var provider = new SlowHandler
            {
                Chat = request =>
                {
                    Check(Interlocked.Increment(ref directCalls) == 1 &&
                        request.RequestUri?.AbsoluteUri == "https://provider.invalid/local/v1/chat/completions" &&
                        request.Headers.Authorization?.Parameter == profiles[1].Keys[0].Secret &&
                        !request.Headers.Any(h => HostProtocol.IsReserved(h.Key)), "Direct bypass or wrong profile");
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"id":"local"}""") };
                }
            };
            await using var server = new AdapterServer(() =>
            {
                Interlocked.Increment(ref launches);
                return WebApplication.CreateBuilder(new WebApplicationOptions
                {
                    Args = ["--OpenCodeAdapter:ListenUrl", url, "--OpenCodeAdapter:UpstreamBaseUrl", TestTls.Base],
                    ContentRootPath = paths.DirectoryPath
                });
            }, services =>
            {
                services.AddHttpClient(DirectTransport.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => provider);
                services.AddHttpClient(HostConnectionService.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler((handler, _) => TestTls.Connect((SocketsHttpHandler)handler,
                        TestTls.Ingress, port, certificate, () => Interlocked.Increment(ref connections)));
            }, dataPaths: paths);
            using var model = new DesktopViewModel(server, new DesktopPreferences(paths), paths, Dispatcher);
            var window = new MainWindow(model)
            {
                ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -10000, Top = -10000, Width = 1060, Height = 780
            };
            MainWindow = window;
            var shown = false;
            window.IsVisibleChanged += (_, _) => shown |= window.IsVisible;
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();
            var tray = new TrayProbe(window);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var token = limit.Token;
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
            static string Body(string modelName) => $$"""{"model":"{{modelName}}","messages":[]}""";
            async Task<string> ChatAsync(int index, string name, HttpStatusCode expected)
            {
                var profile = profiles[index];
                using var request = new HttpRequestMessage(HttpMethod.Post, profile.Settings.Url + "/chat/completions")
                {
                    Content = new StringContent(Body(name), Encoding.UTF8, "application/json")
                };
                request.Headers.Authorization = new("Bearer", profile.LocalKey);
                using var result = await client.SendAsync(request, token);
                Check(result.StatusCode == expected, $"{state} {name}: expected {expected}, got {result.StatusCode}");
                return await result.Content.ReadAsStringAsync(token);
            }

            await tray.StartHiddenAsync().WaitAsync(token);
            var active = server.RunningServices!;
            var live = active.GetRequiredService<AdapterProfile[]>();
            var connection = active.GetRequiredService<HostConnectionService>();
            var metrics = server.Metrics!;
            var configured = state == StartupHost.Offline;
            var label = configured ? "Через AdapterHost" : "Через AdapterHost · Требуется настройка";
            var status = state switch
            {
                StartupHost.Offline => "настроен, связь не проверена",
                StartupHost.Missing => "не настроен",
                _ => "настройки недоступны"
            };
            tray.CheckStartupRoutes(status, label);
            using var health = await client.GetAsync(url + "/health", token);
            Check(!shown && model.Running && model.Error == null && health.IsSuccessStatusCode &&
                connections == 0 && directCalls == 0 && metrics.HistoryCount == 0 &&
                connection.ReadFailed == (state == StartupHost.LostToken) &&
                (configured ? connection.Current?.Revision == saved.Revision : connection.Current == null),
                "Startup must not contact Host, open a wizard or disable the local server");

            var failure = configured ? HttpStatusCode.BadGateway : HttpStatusCode.ServiceUnavailable;
            var failed = await ChatAsync(0, "before", failure);
            await WaitAsync(() => metrics.HistoryCount == 1, "Missing failed request");
            var row = metrics.GetRecentRequests().Single();
            Check(row.Route == RouteMode.AdapterHost && row.StatusCode == (int)failure && row.Model == "before" &&
                failed.Contains(configured ? "upstream_error" : "route_unavailable") &&
                !failed.Contains(device) && !failed.Contains(profiles[0].Keys[0].Secret) &&
                connections == (configured ? 1 : 0) && directCalls == 0 &&
                live[0].Keys[0].Usage() is { Active: 0, Errors: 0, RateLimited: 0 } key &&
                key.Attempts == (configured ? 1 : 0) && key.AvailableAt == default, "Failure bypassed Host or penalized key");
            if (configured) status = "нет связи";
            Check(await ChatAsync(1, "direct", HttpStatusCode.OK) == """{"id":"local"}""", "Direct profile not usable");
            await WaitAsync(() => metrics.HistoryCount == 2, "Direct accounting");
            tray.CheckStartupRoutes(status, label);
            Check(!shown && directCalls == 1 && metrics.GetRecentRequests().First().Route == RouteMode.Direct,
                "Startup traffic or stale tray state");
            tray.ChooseWhileHidden(Item.Open);
            await WaitAsync(() => window.IsVisible && window.OverviewHost.Text.StartsWith("AdapterHost: " + status),
                "Stale overview on restore");
            Check(model.Addresses.Count == 2 && model.Addresses[0].Label == label &&
                model.Addresses[1].Label == "Напрямую", "Wrong setup hint or route");
            Capture(window.Layout, "autostart-" + state.ToString().ToLowerInvariant() + "-ru", folder: "host-settings");
            if (configured)
            {
                Click(window.TrayButton);
                offline.Dispose();
                var builder = TestTls.Builder();
                builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, port, l => l.UseHttps(certificate)));
                await using var host = builder.Build();
                host.Run(async context =>
                {
                    var request = context.Request;
                    using var reader = new StreamReader(request.Body, Encoding.UTF8);
                    Check(Interlocked.Increment(ref received) == 1 && request.IsHttps && request.Method == "POST" &&
                        request.Path == HostProtocol.Route(HostOperation.Chat).Path &&
                        request.Headers.Authorization == "Bearer " + device &&
                        request.Headers[HostProtocol.TargetHeader] == "https://provider.invalid/remote/v1/chat/completions" &&
                        request.Headers[HostProtocol.KeyHeader] == profiles[0].Keys[0].Secret &&
                        await reader.ReadToEndAsync(context.RequestAborted) == Body("after"), "Replayed or misrouted POST");
                    context.Response.Headers[HostProtocol.SourceHeader] = "provider";
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync("""{"id":"recovered"}""", context.RequestAborted);
                });
                await host.StartAsync(token);
                tray.CheckStartupRoutes(status, label);
                Check(received == 0 && connections == 1, "Automatic probe or replay on recovery");
                Check(await ChatAsync(0, "after", HttpStatusCode.OK) == """{"id":"recovered"}""", "Recovery response");
                await WaitAsync(() => metrics.HistoryCount == 3, "Missing recovered request");
                tray.CheckStartupRoutes("получен ответ", label);
                var rows = metrics.GetRecentRequests();
                Check(received == 1 && connections == 2 && rows[2].RequestId == row.RequestId &&
                    rows[0] is { Model: "after", Route: RouteMode.AdapterHost, IsSuccessful: true } &&
                    live[0].Keys[0].Usage() is { Active: 0, Attempts: 2, Errors: 0, RateLimited: 0 } &&
                    connection.Current?.Revision == saved.Revision, "Recovery must only serve the new POST");
                await host.StopAsync(token);
            }
            else
            {
                await model.LanguageCommand.ExecuteAsync("en");
                await WaitAsync(() => model.Addresses[0].Label == "Via AdapterHost · Setup required", "EN setup hint");
                Check(model.Addresses[1].Label == "Direct" && connections == 0 && !connection.Activity.Configured,
                    "Missing device attempted network access");
                Click(window.TrayButton);
            }
            Check(launches == 1 && active == server.RunningServices && directCalls == 1 && model.Running &&
                metrics.ActiveRequestCount == 0, "Restart, replay or direct fallback during startup");
            tray.ChooseWhileHidden(Item.Exit);
            await closed.Task.WaitAsync(token);
            tray.VerifyRemoved();
            Check(server.Snapshot.State == ServerState.Stopped, "Offline autostart did not stop");
            Console.WriteLine($"PASS Autostart {state}: hidden, /health 200, remote {(int)failure}, Direct 200, " +
                (configured ? "HTTPS recovery 200, no replay" : "setup required RU/EN, no Host traffic"));
        }
    }
}
