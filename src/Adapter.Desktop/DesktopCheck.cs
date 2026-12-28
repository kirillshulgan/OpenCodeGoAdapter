using System.IO;
using System.Windows;
using Adapter.Server;
using LiveChartsCore.SkiaSharpView;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Hosting;

namespace Adapter.Desktop;

internal static class DesktopCheck
{
    internal static async Task RunAsync()
    {
        await BuildCheck.RunAsync();
        await using var server = new AdapterServer(() => throw new InvalidOperationException());
        using var model = new DesktopViewModel(server,
            new DesktopPreferences(new ApplicationPaths(Path.GetTempPath())),
            new ApplicationPaths(Path.GetTempPath()), Application.Current.Dispatcher);
        model.HasRequests = true;
        ((ColumnSeries<double>)model.Series[0]).Values = [3, 5, 4, 8, 6, 12, 9, 7, 11, 5];
        var window = new MainWindow(model)
        {
            ShowInTaskbar = false, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000
        };
        window.Show();
        for (var attempt = 0; attempt < 50; attempt++)
        {
            await Task.Delay(100);
            if (window.HasRenderedSeries()) return;
        }
        throw new InvalidOperationException("The chart failed to render.");
    }
}
