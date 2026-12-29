using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Adapter.Desktop;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.Proxy;

internal sealed partial class Checks
{
    private async Task ExercisePrimaryRouteAsync(ApplicationPaths paths, AdapterServer server,
        DesktopViewModel model, MainWindow window, SettingsHost host, SlowHandler provider, HttpClient client, TrayProbe tray)
    {
        async Task<ProfileWindow> OpenAsync()
        {
            var command = window.ChangePrimaryRoute.Command;
            Check(command == model.EditPrimaryRouteCommand && command.CanExecute(null), "Primary command binding");
            _ = Dispatcher.InvokeAsync(() => command.Execute(null));
            await WaitAsync(() => Windows.OfType<ProfileWindow>().Any(w => w.IsVisible), "Primary route editor");
            return Windows.OfType<ProfileWindow>().Single();
        }

        var services = server.RunningServices;
        var settings = server.Settings!;
        var initial = settings.Shared;
        var credentials = File.ReadAllBytes(paths.CredentialsPath);
        var terminal = File.ReadAllBytes(settings.SettingsPath);
        var original = File.ReadAllBytes(settings.SharedPath);
        var manifest = Path.Combine(paths.DirectoryPath, "profiles.json");
        var local = new Uri(client.BaseAddress!, "/v1").AbsoluteUri;
        const string upstream = "https://mock.invalid/v1/";
        var changes = 0;
        void Observe(ConsoleSettings _) => Interlocked.Increment(ref changes);
        settings.SettingsChanged += Observe;
        model.Options.LogLimit = "137";
        window.Navigation.SelectedIndex = (int)DesktopPage.Profiles;
        await WaitAsync(() => window.ChangePrimaryRoute.IsEnabled && window.PrimaryCard.IsVisible, "Primary card");
        Check(window.PrimaryRoute.Text == "Напрямую" && window.ImportProfile.IsVisible, "Primary default");
        var invalid = new ProfileWindow(model, model.Primary! with { Route = RouteMode.Invalid },
            _ => throw new InvalidOperationException("Implicit route repair")) { Owner = window };
        invalid.Show();
        Check(invalid.Route.DirectRoute.IsChecked != true && invalid.Route.HostRoute.IsChecked != true &&
            !invalid.Save.IsEnabled && invalid.Notice.Text == server.Language["Route.Invalid"], "Invalid became Direct");
        invalid.Close();
        var editor = await OpenAsync();
        Check(editor.Title == "Основное подключение" && !editor.Secret.IsVisible && !editor.NameBox.IsVisible &&
            !editor.QuotaBox.IsVisible && editor.UrlBox.IsReadOnly && editor.UpstreamBox.IsReadOnly &&
            editor.UrlBox.Text == local && editor.UpstreamBox.Text == upstream && !editor.Save.IsEnabled,
            "Editable or unexpected primary fields");
        editor.Route.HostRoute.IsChecked = true;
        await WaitAsync(() => editor.Route.CheckRoute.IsEnabled, "Primary Host loaded");
        var configure = Dispatcher.InvokeAsync(() => Click(editor.Route.ConfigureHost));
        await WaitAsync(() => editor.OwnedWindows.OfType<Window>().Any(w => w.IsVisible), "Primary Host setup");
        var setup = editor.OwnedWindows.OfType<Window>().Single();
        var dock = (System.Windows.Controls.DockPanel)setup.Content;
        Check(((Wpf.Ui.Controls.Button)dock.Children[0]).Content.Equals("Вернуться к маршруту"), "Primary back");
        setup.Close();
        // Closing the child enables its owner before ShowDialog returns and resets the verification.
        await configure.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitAsync(() => editor.IsEnabled && editor.Route.CheckRoute.IsEnabled, "Return to primary");
        Check(editor.Route.HostRoute.IsChecked == true && !editor.Save.IsEnabled && editor.UpstreamBox.Text == upstream,
            "Lost primary draft or skipped verification");
        host.DenyChat = true;
        Click(editor.Route.CheckRoute);
        await WaitAsync(() => editor.Route.CheckRoute.IsEnabled, "Primary chat denial");
        Check(!editor.Save.IsEnabled && editor.Route.RouteStatus.Text.Contains(model["Host.Chat"]), "Denied primary chat");
        host.DenyChat = false;
        editor.Close();
        await WaitAsync(() => !model.Busy, "Primary cancel");
        model.Refresh();
        Check(model.Running && model.Addresses.Single().Mode == RouteMode.Direct &&
            model.HostStatus.Contains("операция запрещена"), "Host denial changed local status or route");
        Check(settings.Shared == initial && changes == 0 && !File.Exists(manifest), "Cancelled primary edit persisted");

        editor = await OpenAsync();
        editor.Route.HostRoute.IsChecked = true;
        await WaitAsync(() => editor.Route.CheckRoute.IsEnabled, "Reopen primary");
        host.Targets.Clear();
        Click(editor.Route.CheckRoute);
        await WaitAsync(() => editor.Save.IsEnabled, "Primary permissions");
        Check(host.Targets.SequenceEqual([upstream + "models", upstream + "chat/completions"]), "Primary permissions");
        Capture((FrameworkElement)editor.Content, "primary-route-ru", folder: "host-settings");
        editor.Route.TrustPrompt = _ => false;
        Click(editor.Save);
        Check(editor.IsVisible && changes == 0 && settings.Shared == initial, "Trust declined");
        editor.Route.TrustPrompt = text => text.Contains(local) && text.Contains("two.invalid");
        using (File.OpenRead(settings.SharedPath))
        {
            Click(editor.Save);
            await WaitAsync(() => editor.IsEnabled && editor.Notice.Text == server.Language["Settings.SaveFailed"],
                "Primary write error");
        }
        Check(changes == 0 && settings.Shared == initial && File.ReadAllBytes(settings.SharedPath).SequenceEqual(original),
            "Failed write changed primary route");
        Click(editor.Save);
        await WaitAsync(() => !model.Busy, "Primary saved");
        using var json = JsonDocument.Parse(File.ReadAllBytes(settings.SharedPath));
        Check(changes == 1 && settings.Shared == (initial with { PrimaryRouteMode = RouteMode.AdapterHost }) &&
            json.RootElement.GetProperty("PrimaryRouteMode").GetString() == "AdapterHost" &&
            window.PrimaryRoute.Text == "Через AdapterHost" && !model.RestartPending &&
            model.Options.Dirty && model.Options.LogLimit == "137" && !File.Exists(manifest) &&
            File.ReadAllBytes(settings.SettingsPath).SequenceEqual(terminal), "Primary persistence or settings isolation");
        Capture(window.Layout, "primary-card-ru", folder: "host-settings");
        window.Navigation.SelectedIndex = (int)DesktopPage.Overview;
        var observedCalls = host.Calls;
        model.Refresh();
        await WaitAsync(() => window.OverviewHost.IsVisible && window.OverviewHost.Text.Contains("получен ответ"),
            "Missing Host overview");
        Check(model.Addresses.Single() == new EndpointRoute(local, RouteMode.AdapterHost, "Через AdapterHost") &&
            host.Calls == observedCalls, "Overview probed Host or showed stale route");
        Capture(window.Layout, "routes-ru", folder: "host-settings");
        var connection = services!.GetRequiredService<HostConnectionService>();
        Click(window.TrayButton);
        host.Reject = true;
        var result = await Task.Run(() => connection.CheckAsync(connection.Current!, [], default));
        Check(result.Status == HostCheckStatus.Unauthorized && !window.IsVisible &&
            model.HostStatus.Contains("получен ответ"), "Hidden view polled status or test Host did not reject");
        tray.CheckRemoteFailure();
        Check(host.Calls == observedCalls + 1 && model.Running, "Menu issued an extra probe or stopped local server");
        host.Reject = false;
        window.RestoreFromTray();
        Check(model.HostStatus.Contains("не авторизовано"), "Overview failed to refresh after restore");
        window.Navigation.SelectedIndex = (int)DesktopPage.Profiles;
        await WaitAsync(() => window.ChangePrimaryRoute.IsEnabled, "Return to primary settings");
        var beforeModels = host.Calls;
        host.Models = (request, _) =>
        {
            Check(request.Headers.GetValues(HostProtocol.TargetHeader).Single() == upstream + "models",
                "Wrong primary model destination");
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"id":"primary-demo"},{"id":"test-provider"}]}""")
            };
            response.Headers.Add(HostProtocol.SourceHeader, "provider");
            return Task.FromResult(response);
        };
        _ = Dispatcher.InvokeAsync(() => window.PrimaryModels.Command.Execute(null));
        await WaitAsync(() => Windows.OfType<ModelsWindow>().Any(w => w.IsVisible), "Primary models dialog");
        var models = Windows.OfType<ModelsWindow>().Single();
        var list = (ModelsViewModel)models.DataContext;
        Check(models.Route.Text == "Через AdapterHost" && host.Calls == beforeModels && list.Choices.Length == 1,
            "Primary models route or unexpected request");
        Click(models.RunCheck);
        await WaitAsync(() => !list.Loading, "Primary models response");
        Check(list.Ids is ["primary-demo"] && host.Calls == beforeModels + 1 && server.Metrics!.HistoryCount == 0,
            "Wrong primary models, leaked credentials or chat accounting");
        Capture((FrameworkElement)models.Content, "primary-models-ru", folder: "host-settings");
        models.Close();
        await WaitAsync(() => !model.Busy, "Close primary models");
        model.Options.CancelCommand.Execute(null);
        settings.SettingsChanged -= Observe;

        // Hold one actual loopback request across the route switch. The next one must bypass Host.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Models = async (request, token) =>
        {
            Check(request.RequestUri!.Host == "two.invalid" &&
                request.Headers.GetValues(HostProtocol.TargetHeader).Single() == upstream + "models", "Host target");
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("remote") };
            response.Headers.Add(HostProtocol.SourceHeader, "provider");
            return response;
        };
        provider.Models = (request, _) =>
        {
            Check(request.RequestUri!.AbsoluteUri == upstream + "models" &&
                !request.Headers.Contains(HostProtocol.TargetHeader), "Direct target");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("direct") });
        };
        var pending = client.GetStringAsync("/v1/models");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var calls = host.Calls;
        host.Reject = true;
        await model.LanguageCommand.ExecuteAsync("en");
        editor = await OpenAsync();
        Check(editor.Title == "Primary connection" && editor.Route.HostRoute.IsChecked == true &&
            window.PrimaryRoute.Text == "Via AdapterHost" && !editor.Save.IsEnabled, "EN primary");
        editor.Route.DirectRoute.IsChecked = true;
        Capture((FrameworkElement)editor.Content, "primary-route-en", folder: "host-settings");
        Click(editor.Save);
        await WaitAsync(() => !model.Busy, "Primary offline Direct");
        Check(await client.GetStringAsync("/v1/models") == "direct" && !pending.IsCompleted &&
            host.Calls == calls && window.PrimaryRoute.Text == "Direct", "Direct needed Host or interrupted a request");
        release.TrySetResult();
        Check(await pending == "remote" && server.RunningServices == services, "Running request lost its route");
        host.Models = provider.Models = null;
        host.Reject = false;
        await model.LanguageCommand.ExecuteAsync(initial.Language);
        Check(settings.Shared == initial && !File.Exists(manifest) && HasProfileSecrets(paths, 0) &&
            File.ReadAllBytes(paths.CredentialsPath).SequenceEqual(credentials), "Primary changed files or credentials");
        window.Navigation.SelectedIndex = (int)DesktopPage.Overview;
        Console.WriteLine("Primary Ctrl+2: RU/EN, permissions, trust, rollback, hot switch during HTTP, no import OK");
    }
}
