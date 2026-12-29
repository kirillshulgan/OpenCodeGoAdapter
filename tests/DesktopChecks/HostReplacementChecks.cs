using System.IO;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Adapter.Desktop;
using Microsoft.Extensions.DependencyInjection;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.Proxy;

internal sealed partial class Checks
{
    private static async Task ExerciseHostReplacementAsync(ApplicationPaths paths, AdapterServer server,
        DesktopViewModel model, MainWindow window, SlowHandler provider, SettingsHost host, string url)
    {
        // Add a second relayed endpoint. Restart only for fixture setup, before opening Ctrl+4.
        var manager = server.RunningServices!.GetRequiredService<ProfileManager>();
        var extra = new ProfileEdit("Go", url + "/go/v1", "https://opencode.ai/zen/go/v1/",
            ClientMode.Copilot, QuotaSource.Go, 1, 30, RouteMode.AdapterHost);
        Check(manager.Save(null, extra, "replacement-go-provider").Succeeded, "Prepare shared Host routes");
        await model.ControlCommand.ExecuteAsync("Restart");
        var services = server.RunningServices!;
        var connection = services.GetRequiredService<HostConnectionService>();
        var store = new HostConnectionStore(paths);
        var original = connection.Current!;
        var live = services.GetRequiredService<AdapterProfile[]>();
        var snapshot = live.ToArray();
        var direct = live[0];
        var remote = live[1];
        var go = live[2];
        var file = Path.Combine(paths.DirectoryPath, "profiles.json");
        var profiles = File.ReadAllBytes(file);
        var manifest = File.ReadAllBytes(paths.HostConnectionPath);
        var metrics = server.Metrics!;
        var originalConfirm = model.Confirm;
        var oldToken = new string('b', 64);
        var newToken = new string('a', 64);
        const string next = "https://one.invalid";
        Check(original.Address.Host == "two.invalid" && live.Length == 3 &&
            direct.Settings.RouteMode == RouteMode.Direct && remote.Settings.RouteMode == RouteMode.AdapterHost &&
            go.Settings.RouteMode == RouteMode.AdapterHost, "Expected one direct and two relayed profiles");
        var expected = new[] { remote.Settings.UpstreamBaseUrl + "models", remote.Settings.UpstreamBaseUrl + "chat/completions",
            extra.UpstreamBaseUrl + "models", extra.UpstreamBaseUrl + "chat/completions", UpstreamTarget.GoUsageUrl };
        var changes = 0;
        var prompts = 0;
        var approved = false;
        var denied = true;
        var hold = false;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var localPipe = new Pipe();
        var hostPipe = new Pipe();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = limit.Token;
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
        var sse = new SseClient(client, token);
        var panel = window.HostPanel;

        void Changed() => Interlocked.Increment(ref changes);
        void Unchanged()
        {
            Check(connection.Current == original && changes == 0 && store.Load()?.Revision == original.Revision &&
                File.ReadAllBytes(paths.HostConnectionPath).SequenceEqual(manifest) &&
                Directory.GetFiles(paths.DirectoryPath, "dpapi_host_*.bin").Length == 1,
                "Old Host generation must remain intact");
        }
        async Task VerifyAsync()
        {
            var calls = host.Calls;
            host.Targets.Clear();
            Click(panel.Verify);
            await WaitAsync(() => !model.Busy && panel.Save.IsEnabled, "Verify replacement device");
            Check(host.Calls == calls + 1 && host.Targets.Count == 0, "Draft must only check device status");
            Unchanged();
        }
        async Task SaveAsync(string notice)
        {
            var before = prompts;
            host.Targets.Clear();
            Check(panel.Save.IsEnabled, "Save disabled");
            Click(panel.Save);
            await WaitAsync(() => !model.Busy, "Save replacement");
            Check(prompts == before + 1 && host.Targets.SequenceEqual(expected) &&
                panel.Notice.Text.Contains(model["Host." + notice]), "Missing prompt, permissions or notice: " + notice);
        }
        async Task ModelsAsync(AdapterProfile profile, bool replaced)
        {
            var calls = 0;
            host.Models = (request, _) =>
            {
                Check(++calls == 1 && request.RequestUri!.Host == (replaced ? "one.invalid" : "two.invalid") &&
                    request.Headers.Authorization?.Parameter == (replaced ? newToken : oldToken) &&
                    request.Headers.GetValues(HostProtocol.TargetHeader).Single() == profile.Settings.UpstreamBaseUrl + "models" &&
                    request.Headers.GetValues(HostProtocol.KeyHeader).Single() == profile.Keys.Single().Secret,
                    "Wrong Host generation, profile or key");
                var result = new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent("""{"data":[{"id":"fixture"}]}""") };
                result.Headers.Add(HostProtocol.SourceHeader, "provider");
                return Task.FromResult(result);
            };
            using var request = new HttpRequestMessage(HttpMethod.Get, profile.Settings.Url.TrimEnd('/') + "/models");
            request.Headers.Authorization = new("Bearer", profile.LocalKey);
            using var response = await client.SendAsync(request, token);
            Check(response.IsSuccessStatusCode && calls == 1, "Models did not reach the expected Host");
        }

        connection.SettingsChanged += Changed;
        model.Confirm = text =>
        {
            prompts++;
            Check(text == server.Language.Format("Desktop.Host.Trust", "one.invalid",
                remote.Settings.Url + "\n" + go.Settings.Url) && !text.Contains(oldToken) && !text.Contains(newToken),
                "Trust prompt must name only the new Host and both affected endpoints");
            return approved;
        };
        host.Permission = async (uri, cancellation) =>
        {
            Check(uri.Host == "one.invalid", "Checked permissions against old Host");
            if (uri.AbsolutePath != HostProtocol.Route(HostOperation.GoUsage).CheckPath) return true;
            if (hold)
            {
                entered.TrySetResult();
                await resume.Task.WaitAsync(cancellation);
            }
            return !denied;
        };
        var directCalls = 0;
        var remoteCalls = 0;
        provider.Chat = request =>
        {
            Check(++directCalls == 1 && request.Headers.Authorization?.Parameter == direct.Keys.Single().Secret,
                "Unexpected direct traffic");
            return StreamResponse(localPipe, false);
        };
        host.Chat = request =>
        {
            Check(++remoteCalls == 1 && request.RequestUri!.Host == "two.invalid" &&
                request.Headers.Authorization?.Parameter == oldToken &&
                request.Headers.GetValues(HostProtocol.KeyHeader).Single() == remote.Keys.Single().Secret &&
                request.Headers.GetValues(HostProtocol.TargetHeader).Single() == expected[1], "SSE followed a draft");
            return StreamResponse(hostPipe, true);
        };
        try
        {
            window.Navigation.SelectedIndex = (int)DesktopPage.Settings;
            await WaitAsync(() => panel.Verify.IsEnabled && panel.Address.Text == "https://two.invalid", "Load old Host");
            panel.Address.Text = next;
            var calls = host.Calls;
            panel.Device.Password = oldToken;
            Click(panel.Verify);
            await WaitAsync(() => !model.Busy, "Reject reused token");
            Check(host.Calls == calls && panel.Notice.Text == model["Host.NewTokenRequired"], "Old token left the PC");
            panel.Device.Password = newToken;
            await VerifyAsync();
            calls = host.Calls;
            Click(panel.Save);
            Check(prompts == 1 && host.Calls == calls && panel.Save.IsEnabled, "Declined trust was ignored");
            Unchanged();
            await ModelsAsync(remote, false);

            approved = true;
            await SaveAsync("GoUsage");
            Check(model.HostSettings.HostError && !panel.Save.IsEnabled, "Denied permission accepted");
            Unchanged();
            await ModelsAsync(go, false);
            denied = false;
            await VerifyAsync();
            await localPipe.Writer.WriteAsync(FirstEvent, token);
            using var local = await sse.OpenAsync(direct);
            // Begin a relayed request after consent, while the last permission is still pending.
            hold = true;
            var saving = SaveAsync("ActiveRequests");
            await entered.Task.WaitAsync(token);
            await hostPipe.Writer.WriteAsync(FirstEvent, token);
            using var old = await sse.OpenAsync(remote);
            resume.SetResult();
            await saving;
            hold = false;
            Check(panel.Save.IsEnabled && metrics.ActiveRequestCount == 2, "Lost draft or interrupted SSE");
            Unchanged();
            Capture((System.Windows.FrameworkElement)panel.Content, "host-replacement-busy-ru", folder: "host-settings");
            await sse.FinishAsync(old, hostPipe);
            await WaitAsync(() => metrics.ActiveRequestCount == 1, "Old Host SSE still active");

            using (File.OpenRead(paths.HostConnectionPath)) await SaveAsync("StorageFailed");
            Unchanged();
            await VerifyAsync();
            await SaveAsync("Saved");
            var saved = store.Load()!;
            Check(changes == 1 && saved.Address == new Uri(next) && saved.Revision != original.Revision &&
                saved.Revision == connection.Current?.Revision && !panel.Save.IsEnabled && panel.Device.Password == "" &&
                Directory.GetFiles(paths.DirectoryPath, "dpapi_host_*.bin").Length == 1 &&
                server.RunningServices == services && live.SequenceEqual(snapshot) && !model.RestartPending &&
                File.ReadAllBytes(file).SequenceEqual(profiles) && direct.Keys.Single().Usage().Active == 1,
                "Replacement changed profiles, lost Direct or did not commit exactly once");
            await ModelsAsync(remote, true);
            await ModelsAsync(go, true);
            await sse.FinishAsync(local, localPipe);
            await WaitAsync(() => metrics.ActiveRequestCount == 0, "Direct SSE still active");
            var log = JsonSerializer.Serialize(server.History!.GetSnapshot()) + File.ReadAllText(paths.HostConnectionPath);
            Check(prompts == 5 && directCalls == 1 && remoteCalls == 1 && !log.Contains(oldToken) &&
                !log.Contains(newToken) && live.All(p => !log.Contains(p.Keys.Single().Secret) && !log.Contains(p.LocalKey)),
                "Unexpected traffic, consent count or credential exposure");
            Console.WriteLine("PASS Ctrl+4 replacement: decline, Go denial, concurrent SSE, storage rollback, two routes moved, Direct survived");
        }
        finally
        {
            resume.TrySetResult();
            model.Confirm = originalConfirm;
            connection.SettingsChanged -= Changed;
            host.Permission = null;
            host.Models = null;
            host.Chat = provider.Chat = null;
            await localPipe.Writer.CompleteAsync();
            await hostPipe.Writer.CompleteAsync();
        }
    }
}
