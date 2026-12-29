using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Threading;
using Adapter.Desktop;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Hosting;
using Item = Adapter.Desktop.TrayIcon.Item;

internal sealed partial class Checks
{
    private async Task ExerciseClosePathsAsync(ApplicationPaths paths)
    {
        var file = Path.Combine(paths.DirectoryPath, "desktopsettings.json");
        var prefs = new DesktopPreferences(paths);
        await prefs.LoadAsync();
        Check(!prefs.Invalid && !prefs.CloseToTray && !prefs.MinimizeToTray, "New installation defaults");
        const string invalid = """{"CloseToTray":true,"MinimizeToTray":"false"}""";
        File.WriteAllText(file, invalid);
        await prefs.LoadAsync();
        Check(prefs.Invalid && !prefs.CloseToTray && !prefs.MinimizeToTray, "Partial invalid settings applied");
        try { await prefs.SaveAsync(dark: true); }
        catch (InvalidOperationException) { }
        Check(File.ReadAllText(file) == invalid, "Invalid preferences overwritten");

        File.WriteAllText(file, """{"Theme":"Light","Future":42}""");
        await prefs.LoadAsync();
        Check(!prefs.Invalid && !prefs.CloseToTray && !prefs.MinimizeToTray, "Legacy file defaults");
        foreach (var ending in new[] { false, true })
        {
            if (ending) await prefs.SaveAsync(closeToTray: true, minimizeToTray: true);
            await using var server = new AdapterServer(() => throw new InvalidOperationException());
            using var model = new DesktopViewModel(server, prefs, paths, Dispatcher);
            var window = new MainWindow(model)
            {
                ShowInTaskbar = false, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -10000, Top = -10000, Opacity = 0
            };
            MainWindow = window;
            var removed = 0;
            var closed = false;
            window.Closed += (_, _) => closed = true;
            window.Show();
            window.EnableTray((TrayIcon.Operation operation, ref TrayIcon.IconData data) =>
            {
                if (operation == TrayIcon.Operation.Delete) removed++;
                return true;
            });
            if (ending)
            {
                window.WindowState = WindowState.Maximized;
                window.WindowState = WindowState.Minimized;
                await WaitAsync(() => !window.IsVisible, "Maximized window did not hide");
                window.RestoreFromTray();
                await WaitAsync(() => window.IsVisible && window.WindowState == WindowState.Maximized &&
                    IsZoomed(new WindowInteropHelper(window).Handle), "Lost maximized state");
                window.Close();
                await WaitAsync(() => !window.IsVisible && !closed, "Close did not hide before session end");
                window.PrepareForSessionEnd();
                Check(removed == 1, "Session ending did not immediately remove icon");
            }
            window.Close();
            await WaitAsync(() => closed, "Default close or session end was cancelled");
            Check(removed == 1, "Close cleanup count");
        }
        File.WriteAllText(file, """{"Theme":"Light","Future":42}""");
        Console.WriteLine("Window close: defaults, legacy and invalid preferences, maximize, simulated session end OK");
    }

    [DllImport("user32.dll")] private static extern bool IsZoomed(nint hwnd);

    private sealed class TrayProbe(MainWindow window)
    {
        private readonly bool _native = Environment.GetCommandLineArgs().Contains("--tray-shell");
        private nint _hwnd = new WindowInteropHelper(window).Handle;
        private bool _available;
        private bool _registered;
        private int _adds, _deletes;
        private Item _choice;
        private string _firstRoute = "";
        private readonly Dictionary<Item, (string Text, bool Enabled)> _entries = [];

        // Inspect the real Win32 menu; replace only the blocking user selection.
        private Item Track(nint menu, int x, int y, nint hwnd)
        {
            var route = new StringBuilder(128);
            GetMenuStringW(menu, TrayIcon.FirstRouteId, route, route.Capacity, 0);
            _firstRoute = route.ToString();
            Check(_firstRoute == "" || (GetMenuState(menu, TrayIcon.FirstRouteId, 0) & 3) != 0, "Clickable route");
            foreach (var item in Enum.GetValues<Item>().Where(i => i != Item.None))
            {
                var text = new StringBuilder(128);
                GetMenuStringW(menu, (uint)item, text, text.Capacity, 0);
                _entries[item] = (text.ToString(), (GetMenuState(menu, (uint)item, 0) & 3) == 0);
            }
            return _choice;
        }

        private void Menu(Item choice = Item.None)
        {
            _entries.Clear();
            _choice = choice;
            SelectIcon(0x7B); // WM_CONTEXTMENU
            Check(_entries.Count == 9 && _entries.Values.All(e => e.Text.Length > 0) &&
                !_entries[Item.Routes].Enabled && !_entries[Item.Host].Enabled, "Missing tray menu entries");
        }

        private void CheckState(string status, bool canStart, bool canStop)
        {
            Menu();
            Check(_entries[Item.Status] == (status, false) && _entries[Item.Start].Enabled == canStart &&
                _entries[Item.Stop].Enabled == canStop && _entries[Item.Restart].Enabled == canStop &&
                _entries[Item.Open].Enabled && _entries[Item.Exit].Enabled, $"Tray menu state: {status}");
        }

        private bool Notify(TrayIcon.Operation operation, ref TrayIcon.IconData data)
        {
            if (_hwnd == 0) _hwnd = new WindowInteropHelper(window).Handle;
            Check(data.Window == _hwnd && data.Id == 1 && data.Size == 976, "Tray identity or x64 layout");
            if (operation != TrayIcon.Operation.Delete && !_available) return false;
            if (operation is TrayIcon.Operation.Add or TrayIcon.Operation.Modify)
                Check(data.Icon != 0 && data.Tip!.StartsWith("OpenCode Go Adapter") &&
                    data.CallbackMessage == TrayIcon.Callback, "Missing notification icon or tooltip");
            if (operation == TrayIcon.Operation.SetVersion) Check(data.Version == 4, "Wrong callback version");
            if (_native && !TrayIcon.Shell_NotifyIconW(operation, ref data)) return false;
            switch (operation)
            {
                case TrayIcon.Operation.Add:
                    Check(!_registered, "Duplicate tray registration");
                    _registered = true;
                    _adds++;
                    break;
                case TrayIcon.Operation.Delete:
                    Check(_registered, "Duplicate tray removal");
                    _registered = false;
                    _deletes++;
                    break;
                default:
                    return _registered;
            }
            return true;
        }

        internal void Attach()
        {
            window.EnableTray(Notify, Track);
            Click(window.TrayButton);
            Check(window.IsVisible && window.TrayError.IsVisible && !_registered, "Unreachable window on shell failure");
            _available = true;
            Check(window.EnsureTray() && !window.TrayError.IsVisible, "Tray registration failed");
            window.EnableTray(Notify);
            Check(_adds == 1 && window.TrayButton.Content.Equals("В трей"), "Duplicate tray or RU text");
            CheckState("Сервер: Работает", false, true);
            Check(_entries[Item.Routes].Text == "Напрямую: 1 · Через Host: 0" &&
                _entries[Item.Host].Text.StartsWith("AdapterHost: получен ответ") &&
                _firstRoute.EndsWith("/v1  ·  Напрямую"), "RU routes");
            Check(_entries[Item.Start].Text == "Запустить сервер" && _entries[Item.Stop].Text == "Остановить сервер" &&
                _entries[Item.Restart].Text == "Перезапустить сервер", "RU server actions");
        }

        internal void CheckRemoteFailure()
        {
            CheckState("Сервер: Работает", false, true);
            Check(_entries[Item.Routes].Text == "Напрямую: 0 · Через Host: 1" &&
                _firstRoute.EndsWith("/v1  ·  Через AdapterHost") &&
                _entries[Item.Host].Text.Contains("устройство не авторизовано"), "Stale hidden tray status");
        }

        internal async Task StartHiddenAsync()
        {
            _available = true;
            await window.StartAsync(true, Notify, Track);
            Check(_registered && !window.IsVisible && _adds == 1, "Expected one hidden startup owner");
        }

        internal void CheckStartupRoutes(string status, string label)
        {
            Check(_registered && !window.IsVisible && _adds == 1, "Autostart unexpectedly opened a window");
            CheckState("Сервер: Работает", false, true);
            Check(_entries[Item.Routes].Text == "Напрямую: 1 · Через Host: 1" &&
                _firstRoute.EndsWith("/remote/v1  ·  " + label) &&
                _entries[Item.Host].Text.StartsWith("AdapterHost: " + status), "Stale startup routes: " + status);
        }

        internal void ChooseWhileHidden(Item item)
        {
            Check(_registered && !window.IsVisible && _adds == 1 && _deletes == 0, "Lost hidden tray owner");
            Menu(item);
            Check(_entries[item].Enabled, "Disabled background command");
        }

        internal async Task HideDuringRequestAsync(ApplicationPaths paths, HttpClient client, DesktopViewModel model)
        {
            Check(window.TrayButton.Content.Equals("To tray"), "EN tray text");
            Click(window.TrayButton);
            Check(!window.IsVisible && _registered && model.Running, "Tray did not hide");
            using var contender = new ApplicationInstance(() => paths);
            Check(contender.ExitCode == ApplicationInstance.AlreadyRunning, "Tray lost directory ownership");
            using var health = await client.GetAsync("/health");
            Check(health.IsSuccessStatusCode && model.Active == 1, "Server unavailable in tray");
        }

        internal async Task RestoreAfterRequestAsync(DesktopViewModel model)
        {
            await Task.Delay(650); // Longer than the view's 500 ms refresh interval.
            Check(model.Active == 1 && model.Total == 0, "Hidden UI still polling");
            SelectIcon(0x400); // NIN_SELECT
            Check(window.IsVisible && window.SettingsPage.IsVisible && model.Active == 0 && model.Total == 1,
                "Restore did not refresh the existing page");
            for (var i = 0; i < 3; i++)
            {
                Click(window.TrayButton);
                Check(!window.IsVisible, "Repeated hide failed");
                SelectIcon(0x401); // NIN_KEYSELECT
                Check(window.IsVisible && _adds == 1 && _deletes == 0, "Keyboard restore or duplicate icon");
            }
            if (_native) return;

            // Simulate Explorer losing its registration, then refusing a replacement.
            Click(window.TrayButton);
            _registered = false;
            var recreated = RegisterWindowMessageW("TaskbarCreated");
            SendMessageW(_hwnd, recreated, 0, 0);
            await WaitAsync(() => _adds == 2, "Missing replacement tray icon");
            Check(!window.IsVisible, "Shell recovery reopened the window");
            _available = _registered = false;
            SendMessageW(_hwnd, recreated, 0, 0);
            await WaitAsync(() => window.IsVisible && window.TrayError.IsVisible, "Hidden after failed shell recovery");
            _available = true;
            Check(window.EnsureTray(), "Retry after shell recovery");
        }

        private void SelectIcon(int notification) =>
            SendMessageW(_hwnd, TrayIcon.Callback, 0, (1 << 16) | notification);

        internal async Task ExerciseWindowBehaviorAsync(ApplicationPaths paths, DesktopViewModel model, HttpClient client)
        {
            var file = Path.Combine(paths.DirectoryPath, "desktopsettings.json");
            var original = File.ReadAllText(file);
            var shared = File.ReadAllText(Path.Combine(paths.DirectoryPath, "settings.json"));
            var cli = File.ReadAllText(paths.SettingsPath);
            Check(window.CloseToTray.Content.Equals("Close to tray") &&
                window.MinimizeToTray.Content.Equals("Minimize to tray") &&
                window.CloseToTray.IsChecked == false && window.MinimizeToTray.IsChecked == false, "EN defaults");
            async Task Toggle(CheckBox box)
            {
                Check(box.IsEnabled, "Disabled preference");
                // RaiseEvent alone skips ToggleButton.OnClick and the bound command.
                typeof(ToggleButton).GetMethod("OnClick", System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic)!.Invoke(box, null);
                await model.ToggleWindowBehaviorCommand.ExecutionTask!;
                await Dispatcher.Yield(DispatcherPriority.Background);
                Check(window.CloseToTray.IsChecked == model.CloseToTray &&
                    window.MinimizeToTray.IsChecked == model.MinimizeToTray, "Checkbox out of sync");
            }

            using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                await Toggle(window.CloseToTray);
            Check(model.PreferenceError != null && !model.CloseToTray && File.ReadAllText(file) == original &&
                !Directory.EnumerateFiles(paths.DirectoryPath, "desktopsettings.json.*.tmp").Any(), "Write rollback");
            await Toggle(window.CloseToTray);
            Check(model.PreferenceError == null && model.CloseToTray && !model.MinimizeToTray, "Close only");
            window.WindowState = WindowState.Minimized;
            await Dispatcher.Yield(DispatcherPriority.Background);
            Check(window.IsVisible && window.WindowState == WindowState.Minimized, "Normal taskbar minimize");
            SelectIcon(0x400);
            await WaitAsync(() => window.WindowState == WindowState.Normal && !IsIconic(_hwnd), "Restore taskbar minimize");
            SendMessageW(_hwnd, 0x112, 0xF060, 0); // WM_SYSCOMMAND / SC_CLOSE
            await WaitAsync(() => !window.IsVisible, "System close did not hide");
            using var health = await client.GetAsync("/health");
            Check(health.IsSuccessStatusCode && _registered, "Close stopped server");
            SelectIcon(0x401);
            await Toggle(window.CloseToTray);
            await Toggle(window.MinimizeToTray);
            Check(!model.CloseToTray && model.MinimizeToTray, "Minimize only");
            window.WindowState = WindowState.Minimized;
            await WaitAsync(() => !window.IsVisible, "Minimize did not hide");
            using var minimized = await client.GetAsync("/health");
            Check(minimized.IsSuccessStatusCode && _registered, "Minimize stopped server");
            SelectIcon(0x400);
            await WaitAsync(() => window.IsVisible && window.WindowState == WindowState.Normal &&
                !IsIconic(_hwnd) && window.SettingsPage.IsVisible,
                "Restore minimized window");
            await Toggle(window.CloseToTray);
            await model.ThemeCommand.ExecuteAsync("Dark");
            var saved = new DesktopPreferences(paths);
            await saved.LoadAsync();
            Check(saved is { CloseToTray: true, MinimizeToTray: true, Dark: true, Invalid: false } &&
                File.ReadAllText(file).Contains("\"Future\":42") && cli == File.ReadAllText(paths.SettingsPath) &&
                shared == File.ReadAllText(Path.Combine(paths.DirectoryPath, "settings.json")), "Preference isolation");
            if (!_native)
            {
                _available = _registered = false;
                window.Close();
                await Dispatcher.Yield(DispatcherPriority.Background);
                Check(window.IsVisible && window.TrayError.IsVisible, "Lost window on close without shell");
                window.WindowState = WindowState.Minimized;
                await Dispatcher.Yield(DispatcherPriority.Background);
                Check(window.IsVisible && window.WindowState == WindowState.Minimized, "Lost minimized window");
                window.WindowState = WindowState.Normal;
                _available = true;
                Check(window.EnsureTray(), "Shell retry");
            }
            Console.WriteLine("Window behavior: RU/EN, rollback, independent close/minimize, restore, /health and persistence OK");
        }

        internal async Task ExerciseCommandsAsync(ApplicationPaths paths, DesktopViewModel model,
            HttpClient client, TcpListener port)
        {
            async Task Execute(Item item)
            {
                Menu(item);
                await Dispatcher.Yield(DispatcherPriority.Background);
                if (model.ControlCommand.ExecutionTask is { } pending) await pending;
                await Dispatcher.Yield(DispatcherPriority.Background);
            }

            Click(window.TrayButton);
            CheckState("Server: Running", false, true);
            Check(_firstRoute.EndsWith("/v1  ·  Direct") && _entries[Item.Host].Text.StartsWith("AdapterHost: "),
                "EN route");
            Check(_entries[Item.Start].Text == "Start server" && _entries[Item.Stop].Text == "Stop server" &&
                _entries[Item.Restart].Text == "Restart server", "EN server actions");
            var previous = model.ControlCommand.ExecutionTask;
            await Execute(Item.Start); // A stale selection must not bypass CanExecute.
            Check(ReferenceEquals(previous, model.ControlCommand.ExecutionTask), "Disabled Start executed");
            var checkedBusy = false;
            void ObserveBusy(object? sender, EventArgs args)
            {
                if (!model.Busy || checkedBusy) return;
                checkedBusy = true;
                Menu();
                Check(!_entries[Item.Start].Enabled && !_entries[Item.Stop].Enabled &&
                    !_entries[Item.Restart].Enabled && !_entries[Item.Profiles].Enabled &&
                    _entries[Item.Open].Enabled && _entries[Item.Exit].Enabled, "Busy menu gate");
            }
            model.ControlCommand.CanExecuteChanged += ObserveBusy;
            try { await Execute(Item.Stop); }
            finally { model.ControlCommand.CanExecuteChanged -= ObserveBusy; }
            Check(checkedBusy, "Did not check active operation");
            Check(!model.Running && !window.IsVisible && model.NoAddresses, "Stop must keep Desktop hidden");
            CheckState("Server: Stopped", true, false);
            Check(_firstRoute == "" && _entries[Item.Routes].Text == "No active routes" &&
                _entries[Item.Host].Text == "AdapterHost: no data", "Stale routes after stop");
            using (var contender = new ApplicationInstance(() => paths))
                Check(contender.ExitCode == ApplicationInstance.AlreadyRunning, "Stop released the data directory");
            port.Start();
            try
            {
                await Execute(Item.Start);
                Check(window.IsVisible && model.Error?.Contains(client.BaseAddress!.Authority) == true,
                    "Hidden startup error did not restore the window");
                CheckState("Server: Startup error", true, false);
            }
            finally { port.Stop(); }

            Click(window.TrayButton);
            await Execute(Item.Start);
            using var started = await client.GetAsync("/health");
            Check(!window.IsVisible && model.Running && started.IsSuccessStatusCode, "Start from tray");
            await Execute(Item.Restart);
            using var restarted = await client.GetAsync("/health");
            Check(!window.IsVisible && model.Running && restarted.IsSuccessStatusCode, "Restart from tray");
            CheckState("Server: Running", false, true);

            // Missing test credentials must show the wizard on a visible, disabled owner.
            await Execute(Item.Stop);
            var backup = paths.CredentialsPath + ".tray-test";
            File.Move(paths.CredentialsPath, backup);
            try
            {
                Menu(Item.Start);
                await WaitAsync(() => window.OwnedWindows.OfType<SetupWindow>().Any(w => w.IsVisible), "Tray wizard");
                Check(window.IsVisible && model.Busy, "Hidden owner during tray setup");
                window.OwnedWindows.OfType<SetupWindow>().Single().Close();
                await WaitAsync(() => !model.Busy && model.SetupCancelled, "Cancel tray setup");
                CheckState("Server: Setup required", true, false);
            }
            finally { File.Move(backup, paths.CredentialsPath); }
            Click(window.TrayButton);
            await Execute(Item.Start);
            Check(model.Running && !window.IsVisible, "Retry after cancelled wizard");
            Menu(Item.Profiles);
            await WaitAsync(() => window.IsVisible && window.ProfilesPage.IsVisible && !model.ProfilesLoading,
                "Profiles and keys shortcut");
            model.Page = (int)DesktopPage.Overview;
            Console.WriteLine("Tray menu: RU/EN, stop, mutex, bind failure, retry, restart, /health, setup and profiles OK");
        }

        internal void ExitFromTray()
        {
            Click(window.TrayButton);
            Check(!window.IsVisible && _registered, "Exit scenario must start hidden");
            Menu(Item.Exit);
        }

        internal void VerifyRemoved()
        {
            Check(!_registered && _deletes == 1, "Shell icon not removed on shutdown");
            Console.WriteLine($"Tray ({(_native ? "Windows" : "simulated")}): hide, live HTTP, mutex, paused polling, mouse/keyboard restore and cleanup OK");
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int RegisterWindowMessageW(string name);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int GetMenuStringW(nint menu, uint item, StringBuilder text, int length, uint flags);
        [DllImport("user32.dll")] private static extern uint GetMenuState(nint menu, uint item, uint flags);
        [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
        [DllImport("user32.dll")]
        private static extern nint SendMessageW(nint hwnd, int message, nint w, nint l);
    }
}
