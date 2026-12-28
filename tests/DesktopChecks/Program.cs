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

internal sealed class Checks : App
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
            await ExerciseAsync().WaitAsync(TimeSpan.FromSeconds(45));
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

    private static void Capture(FrameworkElement element, string name, double scale = 1)
    {
        element.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)(scale * element.ActualWidth), (int)(scale * element.ActualHeight),
            96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory("artifacts/stage6");
        using var output = File.Create($"artifacts/stage6/{name}.png");
        encoder.Save(output);
    }

    private async Task ExerciseAsync()
    {
        var directory = Directory.CreateTempSubdirectory("DesktopChecks-");
        try { await RunWindowAsync(new ApplicationPaths(directory.FullName)); }
        finally { directory.Delete(true); }
    }

    private async Task RunWindowAsync(ApplicationPaths paths)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        listener.Stop();

        var provider = new SlowHandler();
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
        }, presenter.ShowAsync, paths);

        using var model = new DesktopViewModel(server, new DesktopPreferences(paths), Dispatcher);
        var window = new MainWindow(model)
        {
            ShowInTaskbar = false, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000, Top = -10000
        };
        MainWindow = window;
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        window.Show();
        var init = model.InitializeAsync();
        await WaitAsync(() => Windows.OfType<SetupWindow>().Any(w => w.IsVisible), "Missing wizard");
        var wizard = Windows.OfType<SetupWindow>().Single();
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
        Check(!File.ReadAllText(paths.CredentialsPath).Contains("test-provider"), "Plaintext credential");
        var saved = new CredentialStore(paths).Load()!;
        Check(saved.Protection == CredentialProtection.WindowsDpapi, "Expected DPAPI");
        await Task.Delay(250);
        Capture(window.Layout, "overview");
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(url) };
        client.DefaultRequestHeaders.Authorization = new("Bearer", saved.AdapterKey);
        using var body = new StringContent("""{"model":"demo","messages":[{"role":"user","content":"private-message"}]}""",
            System.Text.Encoding.UTF8, "application/json");
        var response = client.PostAsync("/v1/chat/completions", body);
        await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitAsync(() => model.Active == 1, "Live counter");
        window.Navigation.SelectedIndex = 2;
        Check(window.SettingsPage.IsVisible && !response.IsCompleted, "Dispatcher blocked");
        var visual = File.ReadAllText(paths.SettingsPath);
        await model.LanguageCommand.ExecuteAsync("en");
        await model.ThemeCommand.ExecuteAsync("Dark");
        Check(model.English && model.Dark && model.PageTitle == "Settings", "Theme or language");
        Check(visual == File.ReadAllText(paths.SettingsPath), "CLI appearance was modified");
        var readback = new DesktopPreferences(paths);
        await readback.LoadAsync();
        Check(readback.Dark, "Theme persistence");
        await Task.Delay(350);
        Capture(window.Layout, "settings");
        provider.Release.TrySetResult();
        using var result = await response;
        Check(result.IsSuccessStatusCode, "Chat failed");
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
        window.Close();
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        busy.Start();
        busy.Stop();
        Console.WriteLine("Wizard, DPAPI, save failure, live HTTP, Dispatcher, RU/EN, themes, scales, restart and close OK");
    }

    private sealed class SlowHandler : HttpMessageHandler
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(token);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }
}
