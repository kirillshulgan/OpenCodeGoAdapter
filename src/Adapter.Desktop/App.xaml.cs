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

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _services?.DisposeAsync().AsTask().GetAwaiter().GetResult();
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

            WebApplicationBuilder? first = WebApplication.CreateBuilder(e.Args);
            _instance = new ApplicationInstance(first.GetDataPaths);
            if (_instance.ExitCode != 0)
            {
                ((IDisposable)first.Configuration).Dispose();
                MessageBox.Show(_instance.Error!, "OpenCode Go Adapter", MessageBoxButton.OK, MessageBoxImage.Warning);
                Shutdown(_instance.ExitCode);
                return;
            }
            var paths = _instance.Paths!;
            var services = new ServiceCollection();
            services.AddSingleton(Dispatcher);
            services.AddSingleton(paths);
            services.AddSingleton<DesktopPreferences>();
            services.AddSingleton<SetupPresenter>();
            services.AddSingleton(sp => new AdapterServer(
                () => Interlocked.Exchange(ref first, null) ?? WebApplication.CreateBuilder(e.Args),
                setup: sp.GetRequiredService<SetupPresenter>().ShowAsync, dataPaths: paths));
            services.AddSingleton<DesktopViewModel>();
            services.AddSingleton<MainWindow>();
            _services = services.BuildServiceProvider();
            var window = _services.GetRequiredService<MainWindow>();
            MainWindow = window;
            window.Closed += (_, _) => Shutdown();
            window.Show();
            var model = _services.GetRequiredService<DesktopViewModel>();
            await model.InitializeAsync();
            if (model.SetupCancelled && window.IsVisible) window.Close();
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
