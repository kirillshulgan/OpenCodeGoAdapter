using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Adapter.Desktop;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.Proxy;

internal sealed partial class Checks : App
{
    [STAThread]
    public static int Main(string[] args)
    {
        var app = new Checks();
        app.Resources = new ResourceDictionary { Source = new Uri("/AdapterDesktop;component/Resources.xaml", UriKind.Relative) };
        return app.Run();
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        try
        {
            ApplyPalette(false);
            if (e.Args is ["--background-check", var directory, var url, "--tray-shell"])
                await ExerciseBackgroundAsync(directory, url, true).WaitAsync(TimeSpan.FromSeconds(75));
            else
                await ExerciseAsync().WaitAsync(TimeSpan.FromSeconds(90));
            Shutdown(0);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            Shutdown(1);
        }
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static async Task WaitAsync(Func<bool> ready, string message)
    {
        for (var n = 0; n < 120; n++)
        {
            if (ready()) return;
            await Task.Delay(40);
        }
        throw new TimeoutException(message);
    }

    private static void Click(ButtonBase button) =>
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static void Capture(FrameworkElement element, string name, double scale = 1, string folder = "stage6")
    {
        element.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)(scale * element.ActualWidth), (int)(scale * element.ActualHeight),
            96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory($"artifacts/{folder}");
        using var output = File.Create($"artifacts/{folder}/{name}.png");
        encoder.Save(output);
    }

    private async Task ExerciseAsync()
    {
        var directory = Directory.CreateTempSubdirectory("DesktopChecks-");
        try
        {
            var paths = new ApplicationPaths(directory.FullName);
            using (var port = new TcpListener(IPAddress.Loopback, 0))
            {
                port.Start();
                var address = $"http://{port.LocalEndpoint}";
                port.Stop();
                await ExerciseBackgroundAsync(Path.Combine(directory.FullName, "Background"), address, false);
            }
            await ExerciseStartupAsync(directory.FullName);
            await ExerciseOfflineStartupAsync(directory.FullName);
            await ExerciseClosePathsAsync(paths);
            await RunWindowAsync(paths);
        }
        finally { directory.Delete(true); }
    }

    private async Task RunWindowAsync(ApplicationPaths paths)
    {
        using var owner = new ApplicationInstance(() => paths);
        Check(owner.ExitCode == 0, "Test data ownership");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        listener.Stop();

        var provider = new SlowHandler();
        var host = new SettingsHost();
        var presenter = new SetupPresenter(Dispatcher);
        var launches = 0;
        await using var server = new AdapterServer(() =>
        {
            Interlocked.Increment(ref launches);
            return WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = ["--OpenCodeAdapter:ListenUrl", url, "--OpenCodeAdapter:UpstreamBaseUrl", "https://mock.invalid/v1/"],
                ContentRootPath = paths.DirectoryPath
            });
        }, services =>
        {
            services.AddSingleton(new CredentialService(new CredentialStore(paths), null, null));
            services.AddHttpClient(OpenCodeProxyService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => provider);
            services.AddHttpClient(HostConnectionService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => host);
        }, presenter.ShowAsync, paths);

        using var model = new DesktopViewModel(server, new DesktopPreferences(paths), paths, Dispatcher);
        var window = new MainWindow(model)
        {
            ShowInTaskbar = false, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000, Top = -10000
        };
        MainWindow = window;
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        window.Show();
        await ExerciseSetupRouteAsync(Path.Combine(paths.DirectoryPath, "FirstHost"), url);
        Check(!model.History.Available && !window.HistoryPage.Reset.IsEnabled &&
            model.History.Placeholder == model.History["Unavailable"], "History before server initialization");
        var init = model.InitializeAsync();
        await WaitAsync(() => Windows.OfType<SetupWindow>().Any(w => w.IsVisible), "Missing wizard");
        var wizard = Windows.OfType<SetupWindow>().Single();
        Check(wizard.Route.DirectRoute.IsChecked == true && host.Calls == 0, "Direct startup contacted Host");
        Click(wizard.SwitchLanguage);
        await WaitAsync(() => wizard.IsEnabled && wizard.Title.StartsWith("First launch"), "English wizard");
        Click(wizard.SwitchLanguage);
        await WaitAsync(() => wizard.IsEnabled && wizard.Title.StartsWith("Первый запуск"), "Russian wizard");
        Capture((FrameworkElement)wizard.Content, "wizard");
        Click(wizard.Generate);
        Check(CredentialService.IsValid(wizard.Local.Password), "Generation");
        var copies = 0;
        wizard.WriteClipboard = value =>
        {
            Check(value == wizard.Local.Password, "Wrong clipboard value");
            copies++;
        };
        wizard.ConfirmPrompt = _ => false;
        Click(wizard.Copy);
        Check(copies == 0, "Clipboard without approval");
        wizard.ConfirmPrompt = key => key == "Connection.Clipboard";
        Click(wizard.Copy);
        Check(copies == 1, "Missing approved copy");
        Click(wizard.Save);
        Check(wizard.Notice.Text == server.Language["Connection.Invalid"], "Validation");
        wizard.Provider.Password = "test-provider";
        Directory.CreateDirectory(paths.CredentialsPath);
        Click(wizard.Save);
        await WaitAsync(() => wizard.Notice.Text == server.Language["Desktop.SaveError"], "Write error");
        Directory.Delete(paths.CredentialsPath);
        Click(wizard.Save);
        await init;
        Check(model.Running && launches == 1, model.Error ?? "Start");
        await ExerciseMissingHostAsync(model, host);
        await ExerciseHostSettingsAsync(paths, server, model, window, host);
        var tray = new TrayProbe(window);
        tray.Attach();
        Check(!File.ReadAllText(paths.CredentialsPath).Contains("test-provider"), "Plaintext credential");
        var saved = new CredentialStore(paths).Load()!;
        Check(saved.Protection == CredentialProtection.WindowsDpapi, "Expected DPAPI");
        await Task.Delay(250);
        Capture(window.Layout, "overview");
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(url) };
        var localKey = saved.AdapterKey ?? throw new InvalidOperationException("Missing local key after setup");
        client.DefaultRequestHeaders.Authorization = new("Bearer", localKey);
        await ExercisePrimaryRouteAsync(paths, server, model, window, host, provider, client, tray);
        using var body = new StringContent("""{"model":"demo","messages":[{"role":"user","content":"private-message"}]}""",
            System.Text.Encoding.UTF8, "application/json");
        var response = client.PostAsync("/v1/chat/completions", body);
        await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitAsync(() => model.Active == 1, "Live counter");
        window.Navigation.SelectedIndex = (int)DesktopPage.Settings;
        Check(window.SettingsPage.IsVisible && !response.IsCompleted, "Dispatcher blocked");
        var visual = File.ReadAllText(paths.SettingsPath);
        Check(window.CloseToTray.Content.Equals("При закрытии сворачивать в трей") &&
            window.MinimizeToTray.Content.Equals("При сворачивании скрывать в трей"), "RU window preferences");
        await model.LanguageCommand.ExecuteAsync("en");
        await model.ThemeCommand.ExecuteAsync("Dark");
        Check(model.English && model.Dark && model.PageTitle == "Settings", "Theme or language");
        Check(visual == File.ReadAllText(paths.SettingsPath), "CLI appearance was modified");
        var readback = new DesktopPreferences(paths);
        await readback.LoadAsync();
        Check(readback.Dark, "Theme persistence");
        await Task.Delay(350);
        Capture(window.Layout, "settings");
        await tray.HideDuringRequestAsync(paths, client, model);
        provider.Release.TrySetResult();
        using var result = await response;
        Check(result.IsSuccessStatusCode, "Chat failed");
        await tray.RestoreAfterRequestAsync(model);
        await tray.ExerciseWindowBehaviorAsync(paths, model, client);
        Check(launches == 1, "Tray started another server");
        window.Navigation.SelectedIndex = 0;
        await WaitAsync(() => model.Total == 1 && model.Active == 0 && window.HasRenderedSeries(), "Chart");
        Check(!model.Events.Any(e => e.Message.Contains("private-message") || e.Message.Contains("test-provider")), "Log exposure");
        foreach (var scale in new[] { 1, 1.5, 2 })
            Capture(window.Layout, $"dark-{scale * 100:0}", scale);
        window.Width = 720;
        window.Height = 460;
        await Task.Delay(100);
        Capture(window.Layout, "compact");
        await model.ControlCommand.ExecuteAsync("Stop");
        Check(!model.Running && model.NoAddresses, "Stop");
        var config = Path.Combine(paths.DirectoryPath, "settings.json");
        var valid = File.ReadAllText(config);
        File.WriteAllText(config, "{");
        await model.ControlCommand.ExecuteAsync("Start");
        Check(model.Error == server.Language["Server.SettingsFailed"] && File.ReadAllText(config) == "{",
            "Damaged settings");
        File.WriteAllText(config, valid);
        using var busy = new TcpListener(IPAddress.Loopback, new Uri(url).Port);
        busy.Start();
        await model.ControlCommand.ExecuteAsync("Start");
        Check(!model.Running && model.Error?.Contains(url) == true, "Bind failure");
        busy.Stop();
        var start = model.ControlCommand.ExecuteAsync("Start");
        Check(!model.ControlCommand.CanExecute("Start") && !model.ControlCommand.CanExecute("Restart"), "Command gate");
        await start;
        await model.ControlCommand.ExecuteAsync("Restart");
        Check(model.Running && launches == 5 && model.Total == 1 && model.English, "Restart");
        await tray.ExerciseCommandsAsync(paths, model, client, busy);
        Check(launches == 10 && model.Total == 1, "Unexpected host starts or lost statistics");
        await ExerciseProfilesAsync(paths, server, model, window, client, url, localKey);
        await ExerciseProfileRoutesAsync(paths, server, model, host, url);
        await ExercisePoolAsync(paths, server, model, window, client, provider);
        await ExerciseModelsAsync(server, model, provider, host, url);
        await ExerciseRouteSwitchAsync(server, model, window, provider, host);
        await ExerciseHostReplacementAsync(paths, server, model, window, provider, host, url);
        await ExerciseHistoryAsync(server, model, window);
        await ExerciseStatisticsAsync(server, model, window);
        await ExerciseJournalAsync(paths, server, model, window);
        Check(model.CloseToTray && model.MinimizeToTray, "Settings lost before Exit");
        tray.ExitFromTray();
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        tray.VerifyRemoved();
        busy.Start();
        busy.Stop();
        Console.WriteLine("Wizard, DPAPI, save failure, live HTTP, Dispatcher, RU/EN, themes, scales, restart, profiles, pool 429/200, Pinned, models, cancellation, history, filters, eviction, reset and close OK");
    }

    private async Task ExerciseProfilesAsync(ApplicationPaths paths, AdapterServer server, DesktopViewModel model,
        MainWindow window, HttpClient client, string url, string localKey)
    {
        void Shot(FrameworkElement element, string name) => Capture(element, name, folder: "stage7");
        async Task<ProfileWindow> OpenEditorAsync(string? identity)
        {
            // ShowDialog runs a nested message loop, so the command is queued instead of awaited.
            _ = Dispatcher.InvokeAsync(() => model.EditProfileCommand.Execute(identity));
            await WaitAsync(() => Windows.OfType<ProfileWindow>().Any(w => w.IsVisible), "Missing profile editor");
            return Windows.OfType<ProfileWindow>().Single();
        }

        var language = server.Language;
        var manifest = Path.Combine(paths.DirectoryPath, "profiles.json");
        var asked = new List<string>();
        var clipboard = new List<string>();
        var answer = false;
        model.Confirm = text =>
        {
            asked.Add(text);
            return answer;
        };
        model.WriteClipboard = clipboard.Add;
        window.Width = 1060;
        window.Height = 750;
        var sawLoading = false;
        void ObserveLoad(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(model.ProfilesLoading) && model.ProfilesLoading)
                sawLoading = !model.CanEditProfiles && !model.NoProfiles;
        }
        model.PropertyChanged += ObserveLoad;
        window.Navigation.SelectedIndex = (int)DesktopPage.Profiles;
        await WaitAsync(() => window.ProfilesPage.IsVisible && model.NoProfiles && model.CanImport, "Empty profiles");
        model.PropertyChanged -= ObserveLoad;
        Check(sawLoading, "Profile loading gate");
        Check(model.PageTitle == "Profiles" && !model.RestartPending && window.ImportProfile.IsVisible, "Empty state");
        Shot(window.Layout, "profiles-empty");

        await model.ImportProfileCommand.ExecuteAsync(null);
        Check(model.Profiles.Count == 1 && model.Profiles[0].Pending && !model.Profiles[0].PoolAvailable &&
            model.RestartPending && !model.CanImport && !window.PrimaryCard.IsVisible && model.Primary == null &&
            model.ProfileNotice == language["Profiles.Restart"], model.ProfileError ?? "Import");
        var first = model.Profiles[0];
        Check(!File.ReadAllText(manifest).Contains(localKey) && !File.ReadAllText(manifest).Contains("test-provider"),
            "Plaintext profile key");
        await model.CopyProfileKeyCommand.ExecuteAsync(first.Identity);
        Check(clipboard.Count == 0 && asked.Count == 1, "Key copied without approval");
        answer = true;
        await model.CopyProfileKeyCommand.ExecuteAsync(first.Identity);
        Check(clipboard is [var copied] && copied == localKey && model.ProfileNotice == language["Connection.Copied"],
            "Approved key copy");
        model.CopyProfileUrlCommand.Execute(first.Url);
        Check(clipboard[^1] == first.Url && model.ProfileNotice == language["Desktop.ProfileCopied"], "Address copy");
        await Task.Delay(150);
        Shot(window.Layout, "profiles-pending");

        await model.ControlCommand.ExecuteAsync("Restart");
        Check(model.Running && !model.RestartPending && !model.Profiles[0].Pending && model.ProfileNotice == null,
            model.Error ?? "Profile start");
        using (var body = new StringContent("""{"model":"demo","messages":[{"role":"user","content":"profile-message"}]}""",
            System.Text.Encoding.UTF8, "application/json"))
        using (var reply = await client.PostAsync(first.Url.TrimEnd('/') + "/chat/completions", body))
            Check(reply.IsSuccessStatusCode, "Profile endpoint");

        var editor = await OpenEditorAsync(null);
        Check(model.Busy && !window.ProfilesPage.IsEnabled && editor.Secret.Password.Length == 0, "Editor gate");
        Shot((FrameworkElement)editor.Content, "profile-editor");
        editor.TimeoutBox.Text = "x";
        Click(editor.Save);
        Check(editor.Notice.Text == language["Desktop.ProfileInvalid"], "Number validation");
        editor.TimeoutBox.Text = "30";
        editor.NameBox.Text = "Second";
        editor.UrlBox.Text = first.Url;
        editor.UpstreamBox.Text = "https://second.invalid/v1/";
        editor.Secret.Password = "second-provider";
        Click(editor.Save);
        await WaitAsync(() => editor.IsEnabled && editor.Notice.Text == language["Desktop.ProfileInvalid"], "Address conflict");
        Check(editor.IsVisible && model.Profiles.Count == 1, "Editor closed after a conflict");
        Shot((FrameworkElement)editor.Content, "profile-editor-error");
        editor.UrlBox.Text = url + "/second/v1";
        Click(editor.Save);
        await WaitAsync(() => !model.Busy && model.Profiles.Count == 2, "Profile save");
        var second = model.Profiles[1];
        Check(second.Label == "Second" && second.Pending && !model.Profiles[0].Pending && model.RestartPending &&
            model.ProfileNotice == language["Profiles.Restart"], "New profile");
        Check(!File.ReadAllText(manifest).Contains("second-provider") &&
            HasProfileSecrets(paths, 4), "Profile key storage");
        await Task.Delay(150);
        Shot(window.Layout, "profiles-list");

        editor = await OpenEditorAsync(second.Identity);
        Check(editor.NameBox.Text == "Second" && editor.UrlBox.Text == second.Url && editor.Secret.Password.Length == 0,
            "Editor values");
        var prompts = new List<string>();
        editor.ConfirmPrompt = key =>
        {
            prompts.Add(key);
            return false;
        };
        editor.UpstreamBox.Text = "https://third.invalid/v1/";
        Click(editor.Save);
        Check(prompts is ["Desktop.ProfileReplacePool"] && editor.IsVisible && editor.IsEnabled, "Pool replacement prompt");
        editor.Close();
        await WaitAsync(() => !model.Busy, "Editor cancel");
        Check(model.ProfileNotice == null && model.Profiles[1].Upstream == "https://second.invalid/v1/", "Cancelled edit");

        await model.ToggleProfileCommand.ExecuteAsync(second.Identity);
        Check(!model.Profiles[1].Enabled && model.Profiles[1].ToggleText == "Enable" && model.ProfileError == null, "Disable");
        await model.ToggleProfileCommand.ExecuteAsync(first.Identity);
        Check(model.Profiles[0].Enabled && model.ProfileError == language["Desktop.ProfileFailed"] &&
            model.ProfileNotice == null, "Last enabled profile");
        await Task.Delay(150);
        Shot(window.Layout, "profiles-error");

        asked.Clear();
        answer = false;
        await model.DeleteProfileCommand.ExecuteAsync(second.Identity);
        Check(model.Profiles.Count == 2 && asked is [var question] && question.Contains("Second"), "Delete without approval");
        answer = true;
        await model.DeleteProfileCommand.ExecuteAsync(second.Identity);
        Check(model.Profiles.Count == 1 && !model.RestartPending && model.ProfileNotice == language["Configuration.Saved"] &&
            HasProfileSecrets(paths, 2), "Delete");

        var valid = File.ReadAllText(manifest);
        File.WriteAllText(manifest, "{");
        await model.LoadProfilesAsync();
        Check(model.ProfilesUnreadable && model.Profiles.Count == 0 && !model.NoProfiles && !model.CanImport &&
            !window.PrimaryCard.IsVisible && model.Primary == null, "Damaged profiles");
        await model.ToggleProfileCommand.ExecuteAsync(first.Identity);
        Check(!window.NewProfile.IsEnabled && model.ProfileError == null && model.ProfileNotice == null &&
            File.ReadAllText(manifest) == "{", "Damaged profiles were modified or conflicting notice shown");
        await Task.Delay(150);
        Shot(window.Layout, "profiles-unreadable");
        File.WriteAllText(manifest, valid);
        await model.LoadProfilesAsync();
        Check(!model.ProfilesUnreadable && model.CanEditProfiles && model.Profiles.Count == 1 &&
            model.ProfileError == null && model.ProfileNotice == null, "Profile recovery");

        await model.ToggleProfileCommand.ExecuteAsync(first.Identity);
        Check(model.ProfileError == language["Desktop.ProfileFailed"], "Last profile after recovery");
        await model.LanguageCommand.ExecuteAsync("ru");
        await model.ThemeCommand.ExecuteAsync("Light");
        Check(model.PageTitle == "Профили" && model.Profiles[0].ToggleText == "Отключить" &&
            model.ProfileError == null && model.ProfileNotice == null, "Russian profiles");
        await Task.Delay(350);
        Shot(window.Layout, "profiles-ru");
        window.Width = 720;
        window.Height = 460;
        await Task.Delay(150);
        Shot(window.Layout, "profiles-compact");
        await model.ControlCommand.ExecuteAsync("Stop");
        editor = await OpenEditorAsync(first.Identity);
        editor.NameBox.Text = "Renamed";
        Click(editor.Save);
        await WaitAsync(() => !model.Busy, "Edit while stopped");
        var stored = AdapterProfiles.Load(paths).Single();
        Check(!model.RestartPending && model.ProfileNotice == language["Desktop.ProfileSaved"] &&
            stored.Settings.Name == "Renamed" && stored.LocalKey == localKey, "Saved profile readback");
        var manager = new ProfileManager(paths, new ProfileStore(paths), []);
        var settings = stored.Settings;
        Check(manager.Save(first.Identity, new ProfileEdit(first.Label, first.Url, first.Upstream,
            settings.Compatibility, settings.Quota, settings.RequestTimeoutMinutes, settings.CooldownSeconds),
            null).Succeeded, "Shared profile write");
        await model.ControlCommand.ExecuteAsync("Start");
        Check(model.Running && model.Profiles.Single().Label == first.Label && !model.RestartPending &&
            model.ProfileNotice == null, "Shared profile readback after start");
        Check(!model.Events.Any(e => e.Message.Contains("profile-message") || e.Message.Contains("second-provider") ||
            e.Message.Contains(localKey)), "Profile log exposure");
    }

    private sealed class SlowHandler : HttpMessageHandler
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource PoolEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource PoolRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int PoolCalls;
        internal bool ExercisePool;
        internal Func<HttpRequestMessage, HttpResponseMessage>? Chat;
        internal Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? Models;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (Chat != null && request.Method == HttpMethod.Post) return Chat(request);
            if (Models != null) return await Models(request, token);
            if (ExercisePool)
            {
                var call = Interlocked.Increment(ref PoolCalls);
                if (call == 1)
                {
                    PoolEntered.TrySetResult();
                    await PoolRelease.Task.WaitAsync(token);
                }
                var response = new HttpResponseMessage(call == 2 ? HttpStatusCode.OK : HttpStatusCode.TooManyRequests)
                    { Content = new StringContent("{}") };
                response.Headers.RetryAfter = new(TimeSpan.FromMinutes(2));
                response.Headers.Add("x-ratelimit-remaining-requests", call == 2 ? "18" : "0");
                response.Headers.Add("x-ratelimit-limit-requests", "20");
                return response;
            }
            Entered.TrySetResult();
            await Release.Task.WaitAsync(token);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }
}
