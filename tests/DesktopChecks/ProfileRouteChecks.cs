using System.IO;
using System.Windows;
using Adapter.Desktop;
using Microsoft.Extensions.DependencyInjection;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.Proxy;

internal sealed partial class Checks
{
    private async Task<ProfileWindow> RouteEditorAsync(DesktopViewModel model, string? identity)
    {
        _ = Dispatcher.InvokeAsync(() => model.EditProfileCommand.Execute(identity));
        await WaitAsync(() => Windows.OfType<ProfileWindow>().Any(w => w.IsVisible), "Route editor");
        return Windows.OfType<ProfileWindow>().Single();
    }

    private async Task ExerciseMissingHostAsync(DesktopViewModel model, SettingsHost host)
    {
        var editor = await RouteEditorAsync(model, null);
        Check(editor.Route.DirectRoute.IsChecked == true && editor.Route.DirectRoute.Content.Equals("Напрямую"),
            "New profiles must start in Direct");
        editor.NameBox.Text = "draft";
        editor.Route.HostRoute.IsChecked = true;
        await WaitAsync(() => editor.Route.ConfigureHost.IsEnabled, "Missing Host setup");
        Check(!editor.Route.CheckRoute.IsEnabled && !editor.Save.IsEnabled && host.Calls == 0, "Unconfigured Host allowed");
        _ = Dispatcher.InvokeAsync(() => Click(editor.Route.ConfigureHost));
        await WaitAsync(() => editor.OwnedWindows.OfType<Window>().Any(w => w.IsVisible), "Nested Host settings");
        var setup = editor.OwnedWindows.OfType<Window>().Single();
        var view = (System.Windows.Controls.DockPanel)setup.Content;
        var panel = (HostSettingsView)((System.Windows.Controls.ScrollViewer)view.Children[1]).Content;
        await WaitAsync(() => panel.Verify.IsEnabled, "Host editor was blocked by the profile command");
        Check(((Wpf.Ui.Controls.Button)view.Children[0]).IsCancel && panel.Device.Password == "",
            "Missing return button or unexpected device secret");
        setup.Close();
        await WaitAsync(() => editor.IsEnabled && editor.IsVisible, "Return from Host settings");
        Check(editor.NameBox.Text == "draft" && editor.Route.HostRoute.IsChecked == true && !editor.Save.IsEnabled,
            "Lost draft or implicitly enabled Host");
        editor.Close();
        await WaitAsync(() => !model.Busy, "Missing Host close");
    }

    private async Task ExerciseProfileRoutesAsync(ApplicationPaths paths, AdapterServer server,
        DesktopViewModel model, SettingsHost host, string url)
    {
        var services = server.RunningServices!;
        var live = services.GetRequiredService<AdapterProfile[]>();
        var before = live.Single();
        var id = before.Settings.Identity;
        var file = Path.Combine(paths.DirectoryPath, "profiles.json");
        var original = File.ReadAllText(file);
        var editor = await RouteEditorAsync(model, id);
        editor.Route.HostRoute.IsChecked = true;
        await WaitAsync(() => editor.Route.CheckRoute.IsEnabled, "Load saved Host");
        Check(!editor.Save.IsEnabled && editor.Route.HostAddress.Text == "https://two.invalid" &&
            editor.Route.HostRoute.Content.Equals("Через AdapterHost"), "Missing Host or unchecked save");
        host.Block = true;
        host.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Click(editor.Route.CheckRoute);
        await host.Entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
        Check(editor.Route.StopCheck.IsVisible && !editor.Save.IsEnabled, "Missing cancel");
        Click(editor.Route.StopCheck);
        await WaitAsync(() => editor.Route.CheckRoute.IsEnabled, "Cancel route verification");
        host.Block = false;
        Check(!editor.Save.IsEnabled && File.ReadAllText(file) == original, "Cancelled verification applied");
        host.DenyChat = true;
        Click(editor.Route.CheckRoute);
        await WaitAsync(() => editor.Route.CheckRoute.IsEnabled, "Chat rejection");
        Check(!editor.Save.IsEnabled && editor.Route.RouteStatus.Text.Contains(model["Host.Chat"]), "Denied chat accepted");
        host.DenyChat = false;
        host.Targets.Clear();
        Click(editor.Route.CheckRoute);
        await WaitAsync(() => editor.Save.IsEnabled, "Verify profile");
        Check(host.Targets.SequenceEqual([before.Settings.UpstreamBaseUrl + "models",
            before.Settings.UpstreamBaseUrl + "chat/completions"]), "Wrong provider targets");
        editor.UrlBox.Text = url + "/different/v1";
        editor.UrlBox.Text = before.Settings.Url;
        Check(!editor.Save.IsEnabled, "Changed local endpoint retained approval");
        Click(editor.Route.CheckRoute);
        await WaitAsync(() => editor.Save.IsEnabled, "Verify original address");
        Capture((FrameworkElement)editor.Content, "verified-route-ru", folder: "host-settings");
        editor.Route.TrustPrompt = _ => false;
        Click(editor.Save);
        Check(editor.IsVisible && File.ReadAllText(file) == original && live[0] == before, "Declined trust applied");
        editor.Route.TrustPrompt = text => text.Contains("two.invalid") && text.Contains(before.Settings.Url);
        using (File.OpenRead(file))
        {
            Click(editor.Save);
            await WaitAsync(() => editor.IsEnabled && editor.Notice.Text == model["ProfileWriteFailed"], "Write error");
        }
        Check(live[0] == before && File.ReadAllText(file) == original, "Failed write changed live route");
        Click(editor.Save);
        await WaitAsync(() => !model.Busy, "Save live route");
        model.Refresh();
        Check(model.Addresses.Single().Mode == RouteMode.AdapterHost, "Stale route after hot switch");
        Check(live[0].Settings.RouteMode == RouteMode.AdapterHost && live[0].Keys == before.Keys &&
            live[0].LocalKey == before.LocalKey && !model.RestartPending && server.RunningServices == services &&
            AdapterProfiles.Load(paths).Single().Settings.RouteMode == RouteMode.AdapterHost, "Live switch lost key or server");

        var calls = host.Calls;
        host.Reject = true;
        editor = await RouteEditorAsync(model, id);
        Check(editor.Route.HostRoute.IsChecked == true, "Remote selection not restored");
        editor.Route.DirectRoute.IsChecked = true;
        Click(editor.Save);
        await WaitAsync(() => !model.Busy, "Offline Direct");
        Check(live[0].Settings.RouteMode == RouteMode.Direct && live[0].Keys == before.Keys &&
            host.Calls == calls && !model.RestartPending, "Direct needed Host access");
        host.Reject = false;
        await model.LanguageCommand.ExecuteAsync("en");
        editor = await RouteEditorAsync(model, null);
        Check(editor.Route.HostRoute.Content.Equals("Via AdapterHost"), "English route");
        editor.UrlBox.Text = url + "/remote/v1";
        editor.Route.HostRoute.IsChecked = true;
        await WaitAsync(() => editor.Route.CheckRoute.IsEnabled, "New Host profile");
        Click(editor.Route.CheckRoute);
        await WaitAsync(() => editor.Save.IsEnabled, "New route check");
        editor.UpstreamBox.Text = "https://opencode.ai/zen/go/v1/";
        Check(!editor.Save.IsEnabled, "Changed provider retained approval");
        Click(editor.Route.CheckRoute);
        await WaitAsync(() => editor.Save.IsEnabled, "Changed route check");
        editor.QuotaBox.SelectedItem = QuotaSource.Go;
        Check(!editor.Save.IsEnabled, "Changed quota retained approval");
        host.Targets.Clear();
        Click(editor.Route.CheckRoute);
        await WaitAsync(() => editor.Save.IsEnabled, "Go usage check");
        Check(host.Targets.SequenceEqual(["https://opencode.ai/zen/go/v1/models",
            "https://opencode.ai/zen/go/v1/chat/completions", UpstreamTarget.GoUsageUrl]), "Go check missing");
        Capture((FrameworkElement)editor.Content, "verified-route-en", folder: "host-settings");
        editor.Route.TrustPrompt = _ => true;
        editor.Secret.Password = "test-route-only-provider";
        Click(editor.Save);
        await WaitAsync(() => !model.Busy, "Save new Host profile");
        var saved = AdapterProfiles.Load(paths);
        model.Refresh();
        Check(model.Addresses.Single().Label == "Direct", "Pending profile exposed as active");
        Check(saved.Length == 2 && saved[1].Settings.RouteMode == RouteMode.AdapterHost &&
            saved[0].Settings.RouteMode == RouteMode.Direct && model.RestartPending && live.Length == 1 &&
            !File.ReadAllText(file).Contains("test-route-only-provider"), "Wrong route after creation");
        Check(services.GetRequiredService<ProfileManager>().Delete(saved[1].Settings.Identity).Succeeded, "Test cleanup");
        await model.LoadProfilesAsync();
        await model.LanguageCommand.ExecuteAsync("ru");
        Console.WriteLine("Ctrl+2 routes: RU/EN, Host setup, cancel, denial, trust, rollback, live switch, offline Direct, Go OK");
    }
}
