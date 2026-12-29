using System.IO;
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
    // A device credential shares the directory, not the profile secret namespace.
    private static bool HasProfileSecrets(ApplicationPaths paths, int count)
    {
        var connection = new HostConnectionStore(paths).Load();
        var files = Directory.GetFiles(paths.DirectoryPath, "dpapi_*.bin").Select(Path.GetFileName).ToArray();
        return connection != null && files.Length == count + 1 &&
            files.Contains($"dpapi_host_{connection.Revision:N}.bin") &&
            files.Count(name => Guid.TryParseExact(Path.GetFileNameWithoutExtension(name)![6..], "N", out _)) == count;
    }

    private sealed class SettingsHost : HttpMessageHandler
    {
        public int Calls;
        public bool Block;
        public bool DenyChat;
        public bool Reject;
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? Models;
        public Func<HttpRequestMessage, HttpResponseMessage>? Chat;
        public Func<Uri, CancellationToken, Task<bool>>? Permission;
        public TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> Targets { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            var uri = request.RequestUri!;
            if (Chat != null && uri.AbsolutePath == HostProtocol.Route(HostOperation.Chat).Path) return Chat(request);
            if (Models != null && uri.AbsolutePath == "/host/v1/models") return await Models(request, token);
            var status = uri.AbsolutePath == HostProtocol.StatusPath;
            Check(!System.Windows.Application.Current.Dispatcher.CheckAccess() &&
                request.Headers.Authorization?.Parameter == new string(uri.Host == "one.invalid" ? 'a' : 'b', 64) &&
                request.Content == null && !request.Headers.Contains(HostProtocol.KeyHeader) &&
                (status ? request.Method == HttpMethod.Get && !request.Headers.Contains(HostProtocol.TargetHeader)
                    : request.Method == HttpMethod.Post && uri.AbsolutePath.StartsWith("/host/v1/check/")),
                "Unexpected device check, credential or dispatcher access");
            if (Block)
            {
                Entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            if (!status) Targets.Add(request.Headers.GetValues(HostProtocol.TargetHeader).Single());
            var denied = !status && (DenyChat && uri.AbsolutePath.EndsWith("/chat") ||
                Permission != null && !await Permission(uri, token));
            var code = Reject ? HttpStatusCode.Unauthorized : status ? HttpStatusCode.OK :
                denied ? HttpStatusCode.Forbidden : HttpStatusCode.NoContent;
            var response = new HttpResponseMessage(code);
            if (status) response.Content = new StringContent("""{"version":"test","protocolVersion":1}""");
            response.Headers.Add(HostProtocol.SourceHeader, "host");
            return response;
        }
    }

    private static async Task ExerciseHostSettingsAsync(ApplicationPaths paths, AdapterServer server,
        DesktopViewModel model, MainWindow window, SettingsHost host)
    {
        var originalConfirm = model.Confirm;
        var panel = window.HostPanel;
        const string first = "https://one.invalid";
        const string second = "https://two.invalid";
        var a = new string('a', 64);
        var b = new string('b', 64);
        var settings = server.Settings!;
        var initial = settings.Shared;
        window.Navigation.SelectedIndex = (int)DesktopPage.Settings;
        await WaitAsync(() => panel.Verify.IsEnabled, "Host panel disabled");
        var service = server.RunningServices!.GetRequiredService<HostConnectionService>();
        Check(panel.Verify.Content.Equals("Проверить соединение") && !panel.Save.IsEnabled &&
            panel.Device.Password == "" && host.Calls == 0, "RU and no automatic connection");
        panel.Address.Text = first + "/v1";
        panel.Device.Password = a;
        Click(panel.Verify);
        Check(model.HostSettings.HostError && host.Calls == 0, "Host accepted a path");
        panel.Address.Text = first;
        Check(panel.Device.Password.Length == 0, "Token followed an address edit");
        panel.Device.Password = a + "a";
        Click(panel.Verify);
        Check(model.HostSettings.HostError && host.Calls == 0, "Truncated invalid token");
        panel.Device.Password = a;
        host.Block = true;
        Click(panel.Verify);
        await host.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Check(panel.Cancel.IsEnabled && !panel.Verify.IsEnabled && model.Busy, "Cancel unavailable");
        Click(panel.Cancel);
        await WaitAsync(() => !model.Busy, "Host HTTP cancellation");
        Check(panel.Address.Text == "" && panel.Device.Password == "" && !panel.Save.IsEnabled, "Stale draft");
        host.Block = false;
        panel.Address.Text = first;
        panel.Device.Password = a;
        host.Reject = true;
        Click(panel.Verify);
        await WaitAsync(() => !model.Busy, "Host rejection");
        Check(panel.Notice.Text == model["Host.Unauthorized"] && !panel.Save.IsEnabled, "Unsafe denial");
        host.Reject = false;
        Click(panel.Verify);
        await WaitAsync(() => panel.Save.IsEnabled, "Verified draft");
        panel.Device.Password = b;
        Check(!panel.Save.IsEnabled, "Token edit preserved verification");
        panel.Device.Password = a;
        Click(panel.Verify);
        await WaitAsync(() => panel.Save.IsEnabled, "Second verification");
        var calls = host.Calls;
        model.Confirm = _ => false;
        Click(panel.Save);
        Check(service.Current == null && host.Calls == calls && !File.Exists(paths.HostConnectionPath),
            "Draft persisted without consent");
        model.Confirm = text => text.Contains("one.invalid") && !text.Contains(a);
        Click(panel.Save);
        await WaitAsync(() => !model.Busy, "Host save");
        var saved = service.Current!;
        Check(saved != null && saved.Revision == new HostConnectionStore(paths).Load()!.Revision &&
            panel.Device.Password == "" && !panel.Save.IsEnabled && host.Calls == calls + 1 &&
            !File.ReadAllText(paths.HostConnectionPath).Contains(a) && settings.Shared == initial,
            "DPAPI persistence, route isolation and second check");
        Capture((System.Windows.FrameworkElement)panel.Content, "host-ru", folder: "host-settings");
        Click(panel.Verify);
        await WaitAsync(() => !model.Busy, "Saved device verification");
        Check(!model.HostSettings.HostError && host.Calls == calls + 2 && !panel.Save.IsEnabled, "Saved token was not reused");
        await model.LanguageCommand.ExecuteAsync("en");
        Check(panel.Verify.Content.Equals("Test connection") && panel.Notice.Text == model["Host.Verified"], "EN");
        panel.Address.Text = second;
        Click(panel.Verify);
        panel.Device.Password = a;
        Click(panel.Verify);
        await WaitAsync(() => !model.Busy, "Reject shared token");
        Check(host.Calls == calls + 2 && panel.Notice.Text == model["Host.NewTokenRequired"], "Sent old token");
        panel.Device.Password = b;
        Click(panel.Verify);
        await WaitAsync(() => panel.Save.IsEnabled, "New device verification");
        await settings.SetPrimaryRouteModeAsync(RouteMode.AdapterHost);
        model.Confirm = text => text.Contains("two.invalid") && text.Contains("/v1") && !text.Contains(b);
        host.DenyChat = true;
        Click(panel.Save);
        await WaitAsync(() => !model.Busy, "Check route permissions");
        Check(model.HostSettings.HostError && panel.Notice.Text.Contains(model["Host.Chat"]) && service.Current == saved &&
            host.Targets.SequenceEqual(["https://mock.invalid/v1/models", "https://mock.invalid/v1/chat/completions"]),
            "Denied replacement changed Host or omitted permissions");
        Click(panel.Cancel);
        Check(panel.Address.Text == first && panel.Device.Password == "" &&
            !JsonSerializer.Serialize(server.History!.GetSnapshot()).Contains(b), "Cancel or log redaction");
        Capture((System.Windows.FrameworkElement)panel.Content, "host-en", folder: "host-settings");
        host.DenyChat = false;
        panel.Address.Text = second;
        panel.Device.Password = b;
        Click(panel.Verify);
        await WaitAsync(() => panel.Save.IsEnabled, "Check before replacement");
        Click(panel.Save);
        await WaitAsync(() => !model.Busy, "Replace saved connection");
        Check(service.Current?.Address == new Uri(second) && service.Current != saved &&
            settings.Current.PrimaryRouteMode == RouteMode.AdapterHost && HasProfileSecrets(paths, 0),
            "Replacement did not retire old DPAPI generation or changed route");
        host.Block = true;
        host.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Click(panel.Verify);
        await host.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        window.Navigation.SelectedIndex = (int)DesktopPage.Overview;
        await WaitAsync(() => !model.Busy, "Navigate away during verification");
        host.Block = false;
        Check(!model.HostSettings.CanSaveHost && panel.Device.Password == "" && panel.Address.Text == "", "Stale host page");
        await settings.SetPrimaryRouteModeAsync(initial.PrimaryRouteMode);
        await model.LanguageCommand.ExecuteAsync(initial.Language);
        model.Confirm = originalConfirm;
        window.Navigation.SelectedIndex = (int)DesktopPage.Overview;
        Console.WriteLine("Host Ctrl+4: RU/EN, validation, cancellation, trust, DPAPI, status and permissions OK");
    }
}
