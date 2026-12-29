using System.ComponentModel;
using System.Globalization;
using System.Windows;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Localization;

namespace Adapter.Desktop;

/// <summary>Edits a profile or just the route of the running primary endpoint.</summary>
public partial class ProfileWindow : Window
{
    private readonly DesktopViewModel _model;
    private readonly LocalizationService _language;
    private readonly ProfileSettings? _old;
    private readonly Func<ProfileEdit, string?, Task<OperationResult>>? _save;
    private readonly Func<RouteMode, Task<OperationResult>>? _savePrimary;
    private bool _saving;

    internal Func<string, bool> ConfirmPrompt { get; set; }

    private ProfileWindow(DesktopViewModel model)
    {
        _model = model;
        _language = model.Language;
        ConfirmPrompt = Confirm;
        InitializeComponent();
        DataContext = _language;
        MaxHeight = SystemParameters.WorkArea.Height;
    }

    internal ProfileWindow(DesktopViewModel model, PrimaryEndpoint endpoint,
        Func<RouteMode, Task<OperationResult>> save) : this(model)
    {
        _savePrimary = save;
        Title = Caption.Text = _language["Desktop.Primary.Title"];
        Hint.Text = _language["Desktop.Primary.Hint"];
        ProfileFields.Visibility = NameBox.Visibility = NameTitle.Visibility = Visibility.Collapsed;
        UrlBox.IsReadOnly = UpstreamBox.IsReadOnly = true;
        UrlBox.Text = endpoint.Url;
        UpstreamBox.Text = endpoint.Upstream;
        InitializeRoute(endpoint.Route);
        Loaded += (_, _) => (Route.HostRoute.IsChecked == true ? Route.HostRoute : Route.DirectRoute).Focus();
    }

    public ProfileWindow(DesktopViewModel model, ProfileSettings? old,
        Func<ProfileEdit, string?, Task<OperationResult>> save) : this(model)
    {
        _old = old;
        _save = save;
        Title = Caption.Text = old?.Label ?? _language["Desktop.ProfileNew"];
        ModeBox.ItemsSource = Enum.GetValues<ClientMode>();
        QuotaBox.ItemsSource = Enum.GetValues<QuotaSource>();
        NameBox.Text = old?.Name ?? "";
        UrlBox.Text = old?.Url ?? "http://127.0.0.1:5150/go/v1";
        UpstreamBox.Text = old?.UpstreamBaseUrl ?? "https://opencode.ai/inference/go/v1/";
        ModeBox.SelectedItem = old?.Compatibility ?? ClientMode.Auto;
        QuotaBox.SelectedItem = old?.Quota ?? QuotaSource.Headers;
        TimeoutBox.Text = (old?.RequestTimeoutMinutes ?? 30).ToString(CultureInfo.InvariantCulture);
        PauseBox.Text = (old?.CooldownSeconds ?? 60).ToString(CultureInfo.InvariantCulture);
        InitializeRoute(old?.RouteMode ?? RouteMode.Direct);
        Loaded += (_, _) => NameBox.Focus();
    }

    private void InitializeRoute(RouteMode initial)
    {
        bool TargetChanged() => _old != null && (_old.Url != UrlBox.Text.Trim() ||
            _old.UpstreamBaseUrl != UpstreamBox.Text.Trim() || !Equals(_old.Quota, QuotaBox.SelectedItem));
        Route.InitializeRoute(_language, initial, _model.ClosingToken, _model.ProfileHostAsync, _model.CreateHostEditor,
            () => (UrlBox.Text.Trim(), UpstreamBox.Text.Trim(),
                _savePrimary != null ? QuotaSource.Headers : QuotaBox.SelectedItem as QuotaSource?),
            () => initial != RouteMode.AdapterHost || TargetChanged(),
            _savePrimary == null ? "Desktop.Route.Back" : "Desktop.Primary.Back", () =>
            {
                Save.IsEnabled = Route.CanApplyRoute() && (_savePrimary == null || Route.SelectedRoute != initial);
                Notice.Text = Route.SelectedRoute == RouteMode.Invalid ? _language["Route.Invalid"] : "";
            });
        UpstreamBox.TextChanged += (_, _) => Route.RouteChanged();
        UrlBox.TextChanged += (_, _) => Route.RouteChanged();
        QuotaBox.SelectionChanged += (_, _) => Route.RouteChanged();
    }

    private bool Confirm(string key) => MessageBox.Show(this, _language[key], Title,
        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private async void SaveProfile(object sender, RoutedEventArgs e)
    {
        if (_saving || !Save.IsEnabled || !Route.CanApplyRoute()) return;
        Notice.Text = "";
        if (_savePrimary != null)
        {
            if (!Route.Approve()) return;
            await SaveAsync(() => _savePrimary(Route.SelectedRoute));
            return;
        }
        var upstream = UpstreamBox.Text.Trim();
        if (!int.TryParse(TimeoutBox.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var timeout) ||
            !int.TryParse(PauseBox.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var pause) ||
            ModeBox.SelectedItem is not ClientMode mode || QuotaBox.SelectedItem is not QuotaSource quota)
        {
            Notice.Text = _language["Desktop.ProfileInvalid"];
            return;
        }
        // The pool belongs to one provider, so a new provider address starts a new pool from the entered key.
        var replace = _old == null || _old.UpstreamBaseUrl != upstream;
        if (_old != null && replace && !ConfirmPrompt("Desktop.ProfileReplacePool")) return;
        if (!Route.Approve()) return;
        var edit = new ProfileEdit(NameBox.Text.Trim(), UrlBox.Text.Trim(), upstream, mode, quota, timeout, pause,
            Route.SelectedRoute);
        var secret = replace ? Secret.Password : null;
        await SaveAsync(() => _save!(edit, secret));
    }

    private async Task SaveAsync(Func<Task<OperationResult>> apply)
    {
        _saving = true;
        IsEnabled = false;
        try
        {
            var result = await apply();
            if (!result.Succeeded)
            {
                Notice.Text = _language[_savePrimary != null ? "Settings.SaveFailed" : result.Status == OperationStatus.InvalidProfile
                    ? "Desktop.ProfileInvalid" : "Desktop.ProfileWriteFailed"];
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
        Route.CloseRoute();
        Secret.Clear();
        base.OnClosed(e);
    }
}
