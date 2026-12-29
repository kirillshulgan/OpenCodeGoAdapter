using System.Windows;
using System.Windows.Media;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Hosting;
using Wpf.Ui.Appearance;

namespace Adapter.Desktop;

public partial class App : Application
{
    private ApplicationInstance? _instance;
    private ServiceProvider? _services;
    private bool _sessionEnding;

    internal static void ApplyPalette(bool dark)
    {
        ApplicationThemeManager.Apply(dark ? ApplicationTheme.Dark : ApplicationTheme.Light);
        void Set(string key, string light, string night)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? night : light));
            brush.Freeze();
            Current.Resources[key] = brush;
        }
        Set("SurfaceBrush", "#F3F6F9", "#101923");
        Set("CardBrush", "#FFFFFF", "#1A2835");
        Set("EdgeBrush", "#DDE5EB", "#344654");
        Set("InkBrush", "#152C40", "#EFF5FA");
        Set("MutedBrush", "#506678", "#B6C7D6");
        Set("AccentInk", "#006B58", "#78E6C7");
        Set("StatusBrush", "#D8F4EB", "#1D493F");
        Set("ErrorBrush", "#AD3038", "#FFA7AA");
        Set("WarningBrush", "#905300", "#F4C574");
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        if (e.Cancel) return;
        _sessionEnding = true;
        if (MainWindow is MainWindow window) window.PrepareForSessionEnd();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            if (_sessionEnding && _services is { } services)
            {
                // There may no longer be a Dispatcher to resume a wizard or an outstanding server command.
                var instance = _instance;
                _instance = null;
                var shutdown = Task.Run(async () =>
                {
                    try { await services.DisposeAsync(); }
                    finally { instance?.Dispose(); }
                });
                shutdown.Wait(TimeSpan.FromSeconds(2));
            }
            else _services?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            base.OnExit(e);
        }
        finally { _instance?.Dispose(); }
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var check = e.Args is ["--self-test"];
        try
        {
            ApplyPalette(false);
            if (check)
            {
                await DesktopCheck.RunAsync();
                Shutdown(0);
                return;
            }

            var automatic = e.Args is [DesktopStartup.Switch, ..];
            var args = automatic ? e.Args[1..] : e.Args;
            WebApplicationBuilder? first = WebApplication.CreateBuilder(args);
            _instance = new ApplicationInstance(first.GetDataPaths);
            if (_instance.ExitCode != 0)
            {
                ((IDisposable)first.Configuration).Dispose();
                if (!automatic || _instance.ExitCode != ApplicationInstance.AlreadyRunning)
                    MessageBox.Show(_instance.Error!, "OpenCode Go Adapter", MessageBoxButton.OK, MessageBoxImage.Warning);
                Shutdown(_instance.ExitCode);
                return;
            }
            var paths = _instance.Paths!;
            var services = new ServiceCollection();
            services.AddSingleton(Dispatcher);
            services.AddSingleton(paths);
            services.AddSingleton<DesktopPreferences>();
            services.AddSingleton(DesktopStartup.ForCurrentUser(paths));
            services.AddSingleton<SetupPresenter>();
            services.AddSingleton(sp => new AdapterServer(
                () => Interlocked.Exchange(ref first, null) ?? WebApplication.CreateBuilder(args),
                setup: sp.GetRequiredService<SetupPresenter>().ShowAsync, dataPaths: paths));
            services.AddSingleton<DesktopViewModel>();
            services.AddSingleton<MainWindow>();
            _services = services.BuildServiceProvider();
            var window = _services.GetRequiredService<MainWindow>();
            MainWindow = window;
            window.Closed += (_, _) => Shutdown();
            await window.StartAsync(automatic);
        }
        catch (Exception ex)
        {
            if (check) Console.Error.WriteLine(ex);
            else MessageBox.Show("Не удалось запустить приложение. / Application startup failed.",
                "OpenCode Go Adapter", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }
}
