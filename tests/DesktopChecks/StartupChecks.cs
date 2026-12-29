using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Adapter.Desktop;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Hosting;
using State = Adapter.Desktop.DesktopStartup.State;

internal sealed partial class Checks
{
    private async Task ExerciseStartupAsync(string root)
    {
        var folder = Path.Combine(root, "Test Startup");
        var file = Path.Combine(folder, DesktopStartup.FileName);
        var bin = Directory.CreateDirectory(Path.Combine(root, "Программа 1")).FullName;
        var exe = Path.Combine(bin, "AdapterDesktop.exe");
        File.Copy(Environment.ProcessPath!, exe); // Never executed. No access to the real Startup folder.
        var directory = Directory.CreateDirectory(Path.Combine(root, "Данные с пробелами")).FullName;
        var paths = new ApplicationPaths(directory + Path.DirectorySeparatorChar);
        using var owner = new ApplicationInstance(() => paths);
        Check(owner.ExitCode == 0, "Autostart test directory");
        var startup = new DesktopStartup(folder, exe, paths);
        var prefs = new DesktopPreferences(paths);
        await prefs.LoadAsync();
        Check(!prefs.StartInTray && startup.Read() == State.Off && !Directory.Exists(folder), "Startup opt-in");
        Check(await Task.Run(() => startup.SetEnabled(true)) == State.On, "Create Windows shortcut");
        var link = DesktopStartup.ReadShortcut(file);
        Check(link.Target == exe && link.WorkingDirectory == bin &&
            link.Arguments == $"--autostart --data-directory \"{directory}\"", "Unexpected shortcut content");
        Check(startup.SetEnabled(true) == State.On && Directory.GetFiles(folder).Length == 1, "Duplicate shortcut");
        var other = new DesktopStartup(folder, exe, new ApplicationPaths(root));
        var moved = new DesktopStartup(folder, Environment.ProcessPath!, paths);
        Check(other.SetEnabled(true) == State.Conflict && other.SetEnabled(false) == State.Conflict &&
            moved.SetEnabled(false) == State.Conflict && startup.Read() == State.On, "Changed another installation");
        Check(startup.SetEnabled(false) == State.Off && !File.Exists(file), "Disable autostart");
        File.WriteAllText(file, "unrelated");
        Check(startup.SetEnabled(true) != State.On && File.ReadAllText(file) == "unrelated", "Replaced foreign file");
        File.Delete(file);
        Console.WriteLine("Startup shortcut: opt-in, unicode, spaces, working directory, exact arguments, conflict and removal OK");

        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var endpoint = (IPEndPoint)probe.LocalEndpoint;
        probe.Stop();
        using var port = new TcpListener(endpoint);
        var url = $"http://127.0.0.1:{endpoint.Port}";
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(url) };
        foreach (var mode in new[] { "visible", "tray", "manual", "shell", "bind", "invalid" })
        {
            if (mode == "bind") port.Start();
            if (mode == "invalid") File.WriteAllText(Path.Combine(directory, "desktopsettings.json"), "{");
            await using var server = new AdapterServer(() => WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = ["--OpenCodeAdapter:ListenUrl", url, "--OpenCodeAdapter:UpstreamBaseUrl", "https://mock.invalid/v1/"],
                ContentRootPath = directory
            }), services => services.AddSingleton(new CredentialService(new CredentialStore(paths),
                "test-local", "test-provider")), dataPaths: paths);
            using var model = new DesktopViewModel(server, new DesktopPreferences(paths), paths, Dispatcher, startup);
            var window = new MainWindow(model)
            {
                ShowInTaskbar = false, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -10000, Top = -10000
            };
            MainWindow = window;
            var shown = false;
            var closed = false;
            var registered = false;
            window.IsVisibleChanged += (_, _) => shown |= window.IsVisible;
            window.Closed += (_, _) => closed = true;
            bool Notify(TrayIcon.Operation op, ref TrayIcon.IconData data)
            {
                if (mode == "shell") return false;
                if (mode == "tray" && Environment.GetCommandLineArgs().Contains("--tray-shell") &&
                    !TrayIcon.Shell_NotifyIconW(op, ref data)) return false;
                registered = op != TrayIcon.Operation.Delete;
                return true;
            }
            await window.StartAsync(mode != "manual", Notify);
            Check(window.IsVisible == (mode != "tray") && shown == window.IsVisible &&
                registered == (mode != "shell"), $"Window state on {mode} startup");
            if (mode == "bind")
            {
                Check(!model.Running && model.Error != null, "Startup error hidden");
                port.Stop();
            }
            else
            {
                using var health = await client.GetAsync("/health");
                Check(health.IsSuccessStatusCode && model.Running, $"Startup HTTP: {mode}");
            }
            if (mode == "visible")
            {
                model.Page = (int)DesktopPage.Settings;
                await WaitAsync(() => window.AutoStart.IsEnabled, "Startup control not enabled");
                Check(window.AutoStart.IsChecked == false && !window.StartInTray.IsEnabled &&
                    window.AutoStart.Content.Equals("Запускать Desktop при входе в Windows"), "Default RU controls");
                await ToggleStartupAsync(window.AutoStart, model);
                Check(model.AutoStart && window.StartInTray.IsEnabled && startup.Read() == State.On, "Enable UI");
                await ToggleStartupAsync(window.StartInTray, model);
                await prefs.LoadAsync();
                Check(prefs.StartInTray && !prefs.CloseToTray && !prefs.MinimizeToTray, "Independent tray preference");
                await model.LanguageCommand.ExecuteAsync("en");
                Check(window.AutoStart.Content.Equals("Start Desktop when I sign in to Windows") &&
                    window.StartInTray.Content.Equals("Start in the tray at sign-in"), "English startup settings");
                using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                    await ToggleStartupAsync(window.AutoStart, model);
                Check(window.AutoStart.IsChecked == true && model.StartupError != null, "Failed removal rollback");
            }
            if (mode == "tray")
            {
                window.RestoreFromTray();
                Check(window.IsVisible && model.Running, "Autostart restore");
                model.Page = (int)DesktopPage.Settings;
                await WaitAsync(() => window.AutoStart.IsEnabled, "Re-read startup shortcut");
                Check(window.AutoStart.IsChecked == true && window.StartInTray.IsChecked == true, "Lost startup state");
                await ToggleStartupAsync(window.AutoStart, model);
                Check(!model.AutoStart && !window.StartInTray.IsEnabled && !File.Exists(file), "Disable UI");
            }
            if (mode == "shell") Check(window.TrayError.IsVisible, "No tray warning");
            if (mode == "invalid") Check(model.PreferenceError != null, "Invalid desktop preferences hidden");
            window.ExitApplication();
            await WaitAsync(() => closed && !registered, "Startup exit");
        }
        Check(!File.Exists(file), "Autostart silently re-enabled");
        Console.WriteLine("Startup window: RU/EN, rollback, visible, no flash, tray restore, manual, shell and error fallback OK");
    }

    private static async Task ToggleStartupAsync(CheckBox box, DesktopViewModel model)
    {
        Check(box.IsEnabled, "Disabled startup setting");
        typeof(ToggleButton).GetMethod("OnClick", System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic)!.Invoke(box, null);
        await (box.Name == "AutoStart" ? model.ToggleStartupCommand.ExecutionTask! :
            model.ToggleWindowBehaviorCommand.ExecutionTask!);
        await Dispatcher.Yield(DispatcherPriority.Background);
    }
}
