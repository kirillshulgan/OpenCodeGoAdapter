using System.Windows;
using System.Windows.Controls;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Proxy;
using OpenCodeGoAdapter.Localization;

namespace Adapter.Desktop;

/// <summary>Shared selector. The target contains addresses only, never API keys.</summary>
public partial class RoutePicker : UserControl
{
    private LocalizationService _language = null!;
    private CancellationToken _closing;
    private Func<Task<HostConnectionService?>> _load = null!;
    private Func<Func<string, bool>, HostSettingsViewModel> _editor = null!;
    private Func<(string Local, string Upstream, QuotaSource? Quota)> _target = null!;
    private Func<bool> _needsCheck = null!;
    private Action _changed = null!;
    private string _backKey = "";
    private Window OwnerWindow => Window.GetWindow(this);
    internal Func<string, bool>? HostTrustPrompt { get; set; }

    public RoutePicker() => InitializeComponent();

    private HostConnectionService? _host;
    private Guid? _verifiedRevision;
    private CancellationTokenSource? _checking;
    private bool _closed;
    private bool _loadingHost;
    internal Func<string, bool>? TrustPrompt { get; set; }

    internal RouteMode SelectedRoute => HostRoute.IsChecked == true ? RouteMode.AdapterHost :
        DirectRoute.IsChecked == true ? RouteMode.Direct : RouteMode.Invalid;

    private bool NeedsPermission => SelectedRoute == RouteMode.AdapterHost && _needsCheck();

    internal bool CanApplyRoute() => !_closed && !_closing.IsCancellationRequested &&
        SelectedRoute != RouteMode.Invalid && _checking == null &&
        (!NeedsPermission || (_verifiedRevision.HasValue && _verifiedRevision == _host?.Current?.Revision));

    internal bool Approve() => CanApplyRoute() && (!NeedsPermission || (ConfirmRoute() && CanApplyRoute()));

    internal void InitializeRoute(LocalizationService language, RouteMode initial, CancellationToken closing,
        Func<Task<HostConnectionService?>> load, Func<Func<string, bool>, HostSettingsViewModel> editor,
        Func<(string Local, string Upstream, QuotaSource? Quota)> target, Func<bool> needsCheck,
        string backKey, Action changed)
    {
        _language = language;
        _closing = closing;
        _load = load;
        _editor = editor;
        _target = target;
        _needsCheck = needsCheck;
        _backKey = backKey;
        _changed = changed;
        DirectRoute.IsChecked = initial == RouteMode.Direct;
        HostRoute.IsChecked = initial == RouteMode.AdapterHost;
        DirectRoute.Checked += (_, _) => RouteChanged();
        HostRoute.Checked += (_, _) => RouteChanged();
        RouteChanged();
    }

    internal void CloseRoute()
    {
        _closed = true;
        _checking?.Cancel();
    }

    internal async void RouteChanged()
    {
        if (_closed) return;
        _checking?.Cancel();
        _verifiedRevision = null;
        var remote = SelectedRoute == RouteMode.AdapterHost;
        RoutePanel.Visibility = remote ? Visibility.Visible : Visibility.Collapsed;
        _changed();
        if (!remote || _loadingHost) return;
        if (_host == null)
        {
            _loadingHost = true;
            CheckRoute.IsEnabled = ConfigureHost.IsEnabled = false;
            RouteStatus.Text = _language["Desktop.Host.Loading"];
            try { _host = await _load(); }
            catch (OperationCanceledException) { return; }
            finally { _loadingHost = false; }
            if (_closed || SelectedRoute != RouteMode.AdapterHost) return;
        }
        UpdateRoute();
    }

    private void UpdateRoute(string? message = null, bool error = false)
    {
        var connection = _host?.Current;
        var busy = _checking != null;
        CheckRoute.IsEnabled = connection != null && !busy;
        ConfigureHost.IsEnabled = _host is { ReadFailed: false } && !busy;
        StopCheck.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        _changed();
        HostAddress.Text = connection?.Address.GetLeftPart(UriPartial.Authority) ?? "";
        RouteStatus.SetResourceReference(TextBlock.ForegroundProperty, error ? "ErrorBrush" : "MutedBrush");
        RouteStatus.Text = message ?? _language[_host == null ? "Desktop.Host.Stopped" :
            _host.ReadFailed ? "Desktop.Host.ReadFailed" : connection == null ? "Desktop.Route.Missing" :
            NeedsPermission ? "Desktop.Route.Required" : "Desktop.Route.Unchanged"];
    }

    private async void VerifyRoute(object sender, RoutedEventArgs e)
    {
        if (_checking != null || SelectedRoute != RouteMode.AdapterHost || _host?.Current is not { } connection) return;
        _verifiedRevision = null;
        var (_, upstream, quota) = _target();
        if (!OpenCodeAdapterOptions.IsValidUpstreamUrl(upstream) || quota == null ||
            (quota == QuotaSource.Go && new Uri(upstream).Authority != "opencode.ai"))
        {
            UpdateRoute(_language["Desktop.Route.Invalid"], true);
            return;
        }
        var permissions = HostPermission.ForEndpoint(new Uri(upstream), quota == QuotaSource.Go);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_closing);
        _checking = operation;
        UpdateRoute(_language["Desktop.Route.Checking"]);
        StopCheck.Focus();
        HostCheckResult? result = null;
        try
        {
            result = await Task.Run(() => _host.CheckAsync(connection, permissions, operation.Token), operation.Token);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        finally { _checking = null; }
        if (_closed) return;
        if (operation.IsCancellationRequested || result == null || _host.Current != connection)
        {
            UpdateRoute();
            return;
        }
        if (result.Value.Status != HostCheckStatus.Success)
        {
            var reason = _language["Desktop.Host." + result.Value.Status];
            if (result.Value.Operation is { } failed) reason += " " + _language["Desktop.Host." + failed];
            UpdateRoute(reason, true);
            return;
        }
        _verifiedRevision = connection.Revision;
        UpdateRoute(_language[quota == QuotaSource.Go ? "Desktop.Route.AllowedGo" : "Desktop.Route.Allowed"]);
    }

    private void CancelCheck(object sender, RoutedEventArgs e) => _checking?.Cancel();

    private bool ConfirmRoute()
    {
        if (_host?.Current is not { } connection) return false;
        var text = _language.Format("Desktop.Route.Trust", connection.Address.Authority, _target().Local);
        return TrustPrompt?.Invoke(text) ?? MessageBox.Show(OwnerWindow, text, OwnerWindow.Title, MessageBoxButton.YesNo,
            MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    private void ConfigureConnection(object sender, RoutedEventArgs e)
    {
        if (_host == null || _checking != null) return;
        var panel = new HostSettingsView { Margin = new Thickness(16) };
        var back = new Wpf.Ui.Controls.Button
        {
            Content = _language[_backKey], IsCancel = true,
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(16, 0, 16, 16)
        };
        DockPanel.SetDock(back, Dock.Bottom);
        var content = new DockPanel();
        content.Children.Add(back);
        content.Children.Add(new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var dialog = new Window
        {
            Title = "AdapterHost", Owner = OwnerWindow, Width = 540, MaxHeight = SystemParameters.WorkArea.Height,
            SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false, Content = content
        };
        dialog.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        var editor = _editor(text => HostTrustPrompt?.Invoke(text) ?? MessageBox.Show(dialog, text, dialog.Title,
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes);
        editor.ClearDeviceField = panel.Device.Clear;
        panel.DataContext = editor;
        dialog.Loaded += async (_, _) => await editor.LoadHostAsync();
        dialog.Closed += (_, _) => editor.DetachHost();
        dialog.ShowDialog();
        if (!_closed) RouteChanged();
    }
}
