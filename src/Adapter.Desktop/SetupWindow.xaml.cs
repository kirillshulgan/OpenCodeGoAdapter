using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Localization;

namespace Adapter.Desktop;

internal sealed class SetupPresenter(Dispatcher dispatcher)
{
    internal async Task<bool> ShowAsync(IServiceProvider services, string url, CancellationToken token)
    {
        return await dispatcher.InvokeAsync(() =>
        {
            token.ThrowIfCancellationRequested();
            if (Application.Current.MainWindow is MainWindow { IsVisible: false } owner)
                owner.RestoreFromTray();
            var dialog = new SetupWindow(services.GetRequiredService<CredentialService>(),
                services.GetRequiredService<LocalizationService>(), services.GetRequiredService<ConsoleSettingsService>(),
                url) { Owner = Application.Current.MainWindow };
            using var registration = token.Register(() => dispatcher.InvokeAsync(() =>
            {
                if (dialog.IsVisible) dialog.Close();
            }));
            return dialog.ShowDialog() == true;
        }, DispatcherPriority.Normal, token);
    }
}

public partial class SetupWindow : Window
{
    private readonly CredentialService _credentials;
    private readonly LocalizationService _language;
    private readonly ConsoleSettingsService _settings;
    internal Func<string, bool> ConfirmPrompt { get; set; }
    internal Action<string> WriteClipboard { get; set; } = Clipboard.SetText;
    private bool _saving;

    public SetupWindow(CredentialService credentials, LocalizationService language, ConsoleSettingsService settings, string url)
    {
        _credentials = credentials;
        _language = language;
        _settings = settings;
        ConfirmPrompt = Confirm;
        InitializeComponent();
        DataContext = language;
        Endpoint.Text = url.TrimEnd('/') + "/v1";
        SwitchLanguage.Content = language.CurrentLanguage == "ru" ? "English" : "Русский";
        MaxHeight = SystemParameters.WorkArea.Height;
        Local.IsEnabled = Generate.IsEnabled = !credentials.LocalFromEnvironment;
        Provider.IsEnabled = !credentials.UpstreamFromEnvironment;
        LocalEnvironment.Visibility = Local.IsEnabled ? Visibility.Collapsed : Visibility.Visible;
        ProviderEnvironment.Visibility = Provider.IsEnabled ? Visibility.Collapsed : Visibility.Visible;
        Local.Password = credentials.LocalKey;
        Provider.Password = credentials.UpstreamKey;
        if (credentials.ReadFailed || (!Local.IsEnabled && !Provider.IsEnabled))
        {
            Save.IsEnabled = Copy.IsEnabled = Generate.IsEnabled = false;
            Notice.Text = language[credentials.ReadFailed ? "Connection.ReadFailed" : "Connection.Invalid"];
        }
        Loaded += (_, _) => (Local.IsEnabled ? Local : Provider).Focus();
    }

    private async void ChangeLanguage(object sender, RoutedEventArgs e)
    {
        _saving = true;
        IsEnabled = false;
        try
        {
            var next = _language.CurrentLanguage == "ru" ? "en" : "ru";
            await _settings.SaveSharedAsync(_settings.Shared with { Language = next });
            DataContext = null;
            DataContext = _language;
            SwitchLanguage.Content = next == "ru" ? "English" : "Русский";
            Notice.Text = Save.IsEnabled ? "" :
                _language[_credentials.ReadFailed ? "Connection.ReadFailed" : "Connection.Invalid"];
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Notice.Text = _language["Settings.SaveFailed"];
        }
        finally { _saving = false; IsEnabled = true; }
    }

    private bool Confirm(string key) => MessageBox.Show(this, _language[key], Title,
        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private void GenerateKey(object sender, RoutedEventArgs e)
    {
        using var existing = Local.SecurePassword;
        if (existing.Length > 0 && !ConfirmPrompt("Connection.Replace")) return;
        Local.Password = CredentialService.GenerateLocalKey();
        Notice.Text = "";
        Provider.Focus();
    }

    private void CopyKey(object sender, RoutedEventArgs e)
    {
        var key = Local.Password;
        if (!CredentialService.IsValid(key) || key == Provider.Password || key == _credentials.UpstreamKey)
        {
            Notice.Text = _language["Connection.Invalid"];
            return;
        }
        if (!ConfirmPrompt("Connection.Clipboard")) return;
        try
        {
            WriteClipboard(key);
            Notice.Text = _language["Connection.Copied"];
        }
        catch (ExternalException) { Notice.Text = _language["Desktop.ClipboardError"]; }
    }

    private async void SaveKeys(object sender, RoutedEventArgs e)
    {
        if (_saving) return;
        var local = Local.Password;
        var provider = Provider.Password;
        if (!CredentialService.IsValid(local) || !CredentialService.IsValid(provider) || local == provider)
        {
            Notice.Text = _language["Connection.Invalid"];
            return;
        }
        var draft = _credentials.Saved with
        {
            Protection = CredentialProtection.WindowsDpapi,
            AdapterKey = local, UpstreamApiKey = provider
        };
        _saving = true;
        IsEnabled = false;
        try
        {
            var result = await Task.Run(() => _credentials.TrySave(draft));
            if (!result.Succeeded)
            {
                Notice.Text = _language["Desktop.SaveError"];
                return;
            }
        }
        finally { _saving = false; IsEnabled = true; }
        DialogResult = true;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_saving) e.Cancel = true;
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        Local.Clear();
        Provider.Clear();
        base.OnClosed(e);
    }
}
