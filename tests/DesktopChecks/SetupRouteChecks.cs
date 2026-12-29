using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using Adapter.Desktop;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.Proxy;

internal sealed partial class Checks
{
    private async Task ExerciseSetupRouteAsync(string directory, string url)
    {
        Directory.CreateDirectory(directory);
        var paths = new ApplicationPaths(directory);
        var presenter = new SetupPresenter(Dispatcher);
        var host = new SettingsHost();
        var direct = new SlowHandler { Models = (_, _) => throw new InvalidOperationException("Direct fallback") };
        const string upstream = "https://mock.invalid/first/v1/";
        await using var server = new AdapterServer(() => WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = ["--OpenCodeAdapter:ListenUrl", url, "--OpenCodeAdapter:UpstreamBaseUrl", upstream],
            ContentRootPath = directory
        }), services =>
        {
            services.AddSingleton(new CredentialService(new CredentialStore(paths), null, null));
            services.AddHttpClient(OpenCodeProxyService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => direct);
            services.AddHttpClient(HostConnectionService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => host);
        }, presenter.ShowAsync, paths);
        async Task<SetupWindow> WizardAsync()
        {
            await WaitAsync(() => Windows.OfType<SetupWindow>().Any(w => w.IsVisible), "First Host setup");
            return Windows.OfType<SetupWindow>().Single();
        }

        var start = Task.Run(() => server.StartAsync());
        var wizard = await WizardAsync();
        var settings = server.Settings!;
        var original = settings.Shared;
        Check(wizard.Route.DirectRoute.IsChecked == true && host.Calls == 0, "Initial route");
        wizard.Route.HostRoute.IsChecked = true;
        await WaitAsync(() => wizard.Route.ConfigureHost.IsEnabled, "Setup without Host");
        Check(!wizard.Save.IsEnabled && !wizard.Route.CheckRoute.IsEnabled, "Unverified setup");
        wizard.Close();
        Check((await start).State == ServerState.SetupRequired && !File.Exists(paths.CredentialsPath) &&
            !File.Exists(paths.HostConnectionPath) && settings.Shared == original, "Setup cancel");

        start = Task.Run(() => server.StartAsync());
        wizard = await WizardAsync();
        var route = wizard.Route;
        Click(wizard.Generate);
        var local = wizard.Local.Password;
        const string provider = "wizard-test-provider";
        wizard.Provider.Password = provider;
        route.HostRoute.IsChecked = true;
        await WaitAsync(() => route.ConfigureHost.IsEnabled, "Pre-start services");
        route.HostTrustPrompt = text => text.Contains("one.invalid") && !text.Contains(provider);
        var configure = Dispatcher.InvokeAsync(() => Click(route.ConfigureHost));
        await WaitAsync(() => wizard.OwnedWindows.OfType<Window>().Any(w => w.IsVisible), "Setup child");
        var dialog = wizard.OwnedWindows.OfType<Window>().Single();
        var dock = (DockPanel)dialog.Content;
        var panel = (HostSettingsView)((ScrollViewer)dock.Children[1]).Content;
        await WaitAsync(() => panel.Verify.IsEnabled, "Pre-start Host loaded");
        Check(((Wpf.Ui.Controls.Button)dock.Children[0]).Content.Equals("Вернуться к мастеру"), "Wizard return label");
        panel.Address.Text = "https://one.invalid";
        panel.Device.Password = new string('a', 64);
        Click(panel.Verify);
        await WaitAsync(() => panel.Save.IsEnabled, "Wizard device check");
        Click(panel.Save);
        await WaitAsync(() => panel.Device.Password.Length == 0 && File.Exists(paths.HostConnectionPath), "Wizard Host save");
        dialog.Close();
        await configure.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(wizard.Local.Password == local && wizard.Provider.Password == provider && route.HostRoute.IsChecked == true &&
            route.CheckRoute.IsEnabled && !wizard.Save.IsEnabled && settings.Shared == original &&
            !File.Exists(paths.CredentialsPath), "Host editor changed credentials or committed route");
        Click(wizard.SwitchLanguage);
        await WaitAsync(() => wizard.IsEnabled && route.HostRoute.Content.Equals("Via AdapterHost"), "Wizard EN");
        Check(wizard.Provider.Password == provider && !wizard.Save.IsEnabled, "Language lost draft or enabled start");
        host.Block = true;
        Click(route.CheckRoute);
        await host.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Click(route.StopCheck);
        await WaitAsync(() => route.CheckRoute.IsEnabled, "Wizard cancel verification");
        host.Block = false;
        host.DenyChat = true;
        Click(route.CheckRoute);
        await WaitAsync(() => route.CheckRoute.IsEnabled, "Wizard deny chat");
        Check(!wizard.Save.IsEnabled && route.RouteStatus.Text.Contains(server.Language["Desktop.Host.Chat"]),
            "Wizard accepted forbidden chat");
        host.DenyChat = false;
        Click(wizard.SwitchLanguage);
        await WaitAsync(() => wizard.IsEnabled && route.HostRoute.Content.Equals("Через AdapterHost"), "Wizard RU");
        host.Targets.Clear();
        Click(route.CheckRoute);
        await WaitAsync(() => wizard.Save.IsEnabled, "Wizard route verification");
        Check(host.Targets.SequenceEqual([upstream + "models", upstream + "chat/completions"]) &&
            server.RunningServices == null && wizard.Destination.Text == upstream, "Wrong pre-start targets");
        using (var probe = new TcpListener(IPAddress.Loopback, new Uri(url).Port)) probe.Start();
        // Do not render even masked credential lengths in the shared wizard snapshot.
        wizard.Local.Clear();
        wizard.Provider.Clear();
        Capture((FrameworkElement)wizard.Content, "wizard-route-ru", folder: "host-settings");
        wizard.Local.Password = local;
        wizard.Provider.Password = provider;
        var changed = 0;
        void Observe(ConsoleSettings _) => Interlocked.Increment(ref changed);
        settings.SettingsChanged += Observe;
        route.TrustPrompt = _ => false;
        Click(wizard.Save);
        Check(wizard.IsVisible && !File.Exists(paths.CredentialsPath) && settings.Shared == original, "Declined trust");
        route.TrustPrompt = text => text.Contains("one.invalid") && text.Contains(url) && !text.Contains(provider);
        var before = File.ReadAllBytes(settings.SharedPath);
        using (File.OpenRead(settings.SharedPath))
        {
            Click(wizard.Save);
            await WaitAsync(() => wizard.IsEnabled && wizard.Notice.Text == server.Language["Settings.SaveFailed"],
                "Route write failure");
        }
        Check(!File.Exists(paths.CredentialsPath), "Usable credentials persisted before route");
        Directory.CreateDirectory(paths.CredentialsPath);
        Click(wizard.Save);
        await WaitAsync(() => wizard.IsEnabled && wizard.Notice.Text == server.Language["Desktop.SaveError"],
            "Wizard credential write failure");
        Directory.Delete(paths.CredentialsPath);
        Check(changed == 0 && settings.Shared == original && File.ReadAllBytes(settings.SharedPath).SequenceEqual(before) &&
            wizard.Provider.Password == provider && wizard.Local.Password == local && !start.IsCompleted, "Setup rollback");
        Click(wizard.Save);
        Check((await start.WaitAsync(TimeSpan.FromSeconds(10))).State == ServerState.Running &&
            settings.Current.PrimaryRouteMode == RouteMode.AdapterHost && changed == 1, "Host setup start");
        settings.SettingsChanged -= Observe;
        Check(!File.Exists(Path.Combine(directory, "profiles.json")) && HasProfileSecrets(paths, 0) &&
            new CredentialStore(paths).Load()!.Protection == CredentialProtection.WindowsDpapi &&
            wizard.Local.Password.Length == 0 && wizard.Provider.Password.Length == 0, "Wizard persistence or cleanup");
        host.Models = (request, _) =>
        {
            Check(request.RequestUri!.Host == "one.invalid" &&
                request.Headers.GetValues(HostProtocol.TargetHeader).Single() == upstream + "models" &&
                request.Headers.GetValues(HostProtocol.KeyHeader).Single() == provider, "First Host request");
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("via-host") };
            response.Headers.Add(HostProtocol.SourceHeader, "provider");
            return Task.FromResult(response);
        };
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(url) };
        client.DefaultRequestHeaders.Authorization = new("Bearer", local);
        Check(await client.GetStringAsync("/v1/models") == "via-host", "First GET did not use Host");
        Check((await server.RestartAsync()).State == ServerState.Running &&
            await client.GetStringAsync("/v1/models") == "via-host", "Restart lost wizard route");
        Console.WriteLine("Wizard Host: RU/EN, pre-bind setup, permissions, trust, rollback, DPAPI, first GET and restart OK");
    }
}
