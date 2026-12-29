using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Localization;
using OpenCodeGoAdapter.Proxy;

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
            var dialog = new SetupWindow(services, url, token) { Owner = Application.Current.MainWindow };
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
    private readonly CancellationToken _closing;
    private readonly bool _blocked;
    internal Func<string, bool> ConfirmPrompt { get; set; }
    internal Action<string> WriteClipboard { get; set; } = Clipboard.SetText;
    private bool _saving;

    internal SetupWindow(IServiceProvider services, string url, CancellationToken token)
    {
        var credentials = _credentials = services.GetRequiredService<CredentialService>();
        var language = _language = services.GetRequiredService<LocalizationService>();
        _settings = services.GetRequiredService<ConsoleSettingsService>();
        _closing = token;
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
        _blocked = credentials.ReadFailed || (!Local.IsEnabled && !Provider.IsEnabled);
        if (_blocked) Copy.IsEnabled = Generate.IsEnabled = false;
        // IOptions<OpenCodeAdapterOptions> would validate and cache an incomplete credential pair.
        var upstream = services.GetRequiredService<IConfiguration>()["OpenCodeAdapter:UpstreamBaseUrl"]
            ?? new OpenCodeAdapterOptions().UpstreamBaseUrl;
        var valid = OpenCodeAdapterOptions.IsValidUpstreamUrl(upstream);
        Destination.Text = valid ? upstream : "";
        var primary = new PrimaryEndpoint(Endpoint.Text, upstream, _settings.Current.PrimaryRouteMode);
        Route.IsEnabled = !_blocked && valid;
        Route.InitializeRoute(language, primary.Route, token,
            () => Task.Run(() => valid && !_blocked ? services.GetService<HostConnectionService>() : null, token),
            confirm => new HostSettingsViewModel(services, primary, token, confirm),
            () => (primary.Url, upstream, QuotaSource.Headers), () => true, "Desktop.SetupBack", () =>
            {
                Save.IsEnabled = !_blocked && valid && Route.CanApplyRoute();
                Notice.Text = _blocked ? language[credentials.ReadFailed ? "Connection.ReadFailed" : "Connection.Invalid"] :
                    !valid ? language["Desktop.Route.Invalid"] :
                    Route.SelectedRoute == RouteMode.Invalid ? language["Route.Invalid"] : "";
            });
        Loaded += (_, _) => (Local.IsEnabled ? Local : Provider).Focus();
    }

    private async void ChangeLanguage(object sender, RoutedEventArgs e)
    {
        _saving = true;
        IsEnabled = false;
        try
        {
            var next = _language.CurrentLanguage == "ru" ? "en" : "ru";
            await Task.Run(() => _settings.SaveSharedAsync(_settings.Shared with { Language = next }, _closing));
            DataContext = null;
            DataContext = _language;
            SwitchLanguage.Content = next == "ru" ? "English" : "Русский";
            Route.RouteChanged();
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested) { }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Notice.Text = _language["Settings.SaveFailed"];
        }
        finally { EndWrite(); }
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
        if (_saving || _blocked || !Save.IsEnabled || !Route.CanApplyRoute()) return;
        var local = Local.Password;
        var provider = Provider.Password;
        if (!CredentialService.IsValidPair(local, provider))
        {
            Notice.Text = _language["Connection.Invalid"];
            return;
        }
        if (!Route.Approve()) return;
        var mode = Route.SelectedRoute;
        var draft = _credentials.Saved with
        {
            Protection = CredentialProtection.WindowsDpapi,
            AdapterKey = local, UpstreamApiKey = provider
        };
        _saving = true;
        IsEnabled = false;
        try
        {
            var result = await Task.Run(() => _settings.SaveSetupAsync(mode, _credentials, draft, _closing), _closing);
            if (!result.Succeeded)
            {
                Notice.Text = _language["Desktop.SaveError"];
                return;
            }
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested) { return; }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or
            InvalidOperationException or System.Text.Json.JsonException)
        {
            Notice.Text = _language["Settings.SaveFailed"];
            return;
        }
        finally { EndWrite(); }
        if (IsVisible) DialogResult = true;
    }

    private void EndWrite()
    {
        _saving = false;
        IsEnabled = true;
        if (_closing.IsCancellationRequested && IsVisible) Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_saving) e.Cancel = true;
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        Route.CloseRoute();
        Local.Clear();
        Provider.Clear();
        base.OnClosed(e);
    }
}
