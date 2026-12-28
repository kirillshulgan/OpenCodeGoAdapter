using System.ComponentModel;
using System.Globalization;
using System.Windows;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Localization;

namespace Adapter.Desktop;

/// <summary>Collects profile fields. Validation and storage stay in <see cref="ProfileManager"/>.</summary>
public partial class ProfileWindow : Window
{
    private readonly LocalizationService _language;
    private readonly ProfileSettings? _old;
    private readonly Func<ProfileEdit, string?, Task<OperationResult>> _save;
    private bool _saving;

    internal Func<string, bool> ConfirmPrompt { get; set; }

    public ProfileWindow(LocalizationService language, ProfileSettings? old,
        Func<ProfileEdit, string?, Task<OperationResult>> save)
    {
        _language = language;
        _old = old;
        _save = save;
        ConfirmPrompt = Confirm;
        InitializeComponent();
        DataContext = language;
        Title = Caption.Text = old?.Label ?? language["Desktop.ProfileNew"];
        MaxHeight = SystemParameters.WorkArea.Height;
        ModeBox.ItemsSource = Enum.GetValues<ClientMode>();
        QuotaBox.ItemsSource = Enum.GetValues<QuotaSource>();
        NameBox.Text = old?.Name ?? "";
        UrlBox.Text = old?.Url ?? "http://127.0.0.1:5150/go/v1";
        UpstreamBox.Text = old?.UpstreamBaseUrl ?? "https://opencode.ai/inference/go/v1/";
        ModeBox.SelectedItem = old?.Compatibility ?? ClientMode.Auto;
        QuotaBox.SelectedItem = old?.Quota ?? QuotaSource.Headers;
        TimeoutBox.Text = (old?.RequestTimeoutMinutes ?? 30).ToString(CultureInfo.InvariantCulture);
        PauseBox.Text = (old?.CooldownSeconds ?? 60).ToString(CultureInfo.InvariantCulture);
        Loaded += (_, _) => NameBox.Focus();
    }

    private bool Confirm(string key) => MessageBox.Show(this, _language[key], Title,
        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private async void SaveProfile(object sender, RoutedEventArgs e)
    {
        if (_saving) return;
        Notice.Text = "";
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
        var edit = new ProfileEdit(NameBox.Text.Trim(), UrlBox.Text.Trim(), upstream, mode, quota, timeout, pause);
        var secret = replace ? Secret.Password : null;
        _saving = true;
        IsEnabled = false;
        try
        {
            var result = await _save(edit, secret);
            if (!result.Succeeded)
            {
                Notice.Text = _language[result.Status == OperationStatus.InvalidProfile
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
        Secret.Clear();
        base.OnClosed(e);
    }
}
