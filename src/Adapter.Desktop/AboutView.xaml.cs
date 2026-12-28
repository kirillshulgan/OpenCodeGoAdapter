using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;

namespace Adapter.Desktop;

public partial class AboutView : UserControl
{
    private static readonly Assembly Desktop = typeof(AboutView).Assembly;
    public string Libraries { get; } = Desktop.GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(a => a.Key == "DesktopLibraries").Value ?? "";
    public string LicenseText { get; } = Read("AdapterLicense") + Environment.NewLine + Read("DesktopNotices");

    public AboutView() => InitializeComponent();

    private static string Read(string name)
    {
        using var reader = new StreamReader(Desktop.GetManifestResourceStream(name)!);
        return reader.ReadToEnd();
    }

    private void Repository(object sender, RoutedEventArgs e)
    {
        Failed.Visibility = Visibility.Collapsed;
        try
        {
            Process.Start(new ProcessStartInfo("https://github.com/kirillshulgan/OpenCodeGoAdapter")
                { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            Failed.Visibility = Visibility.Visible;
        }
    }
}
