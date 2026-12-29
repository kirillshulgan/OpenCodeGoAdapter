using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Localization;
using OpenCodeGoAdapter.Proxy;

namespace Adapter.Desktop;

public enum DesktopPage { Overview, Profiles, Activity, Settings, History, Statistics }

public sealed record PrimaryEndpoint(string Url, string Upstream, RouteMode Route);

/// <summary>Display data only. Secrets are read on demand and never kept in the list.</summary>
public sealed record ProfileItem(string Identity, string Label, string Url, string Upstream, string Details,
    bool Enabled, bool Pending, string ToggleText, bool PoolAvailable, RouteMode Route)
{
    public bool ModelsAvailable => Enabled && PoolAvailable && Route is RouteMode.Direct or RouteMode.AdapterHost;
}

public sealed partial class DesktopViewModel
{
    // Listener changes are written to disk and picked up by the next start, so they also work while stopped.
    private readonly ProfileManager _profiles;
    private ProfileSettings[] _saved = [];
    private Task? _loading;
    private int _loadTicket;

    internal LocalizationService Language => _server.Language;
    internal Func<string, bool> Confirm { get; set; } = _ => false;
    internal Action<string> WriteClipboard { get; set; } = _ => { };
    internal Action<PoolViewModel> ShowPool { get; set; } = _ => { };
    internal Action<ModelsViewModel> ShowModels { get; set; } = _ => { };
    internal Func<ProfileSettings?, Func<ProfileEdit, string?, Task<OperationResult>>, bool> ShowEditor { get; set; } =
        (_, _) => false;
    internal Func<PrimaryEndpoint, Func<RouteMode, Task<OperationResult>>, bool> ShowPrimaryEditor { get; set; } =
        (_, _) => false;

    public bool CanEditProfiles => !Busy && !ProfilesLoading && !ProfilesUnreadable;
    public bool NoProfiles => Profiles.Count == 0 && !ProfilesUnreadable && !ProfilesLoading;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(NoProfiles)), NotifyPropertyChangedFor(nameof(CanEditProfiles))]
    private bool profilesLoading;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NoProfiles))]
    private IReadOnlyList<ProfileItem> profiles = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NoProfiles)), NotifyPropertyChangedFor(nameof(CanEditProfiles))]
    private bool profilesUnreadable;
    [ObservableProperty] private bool restartPending;
    [ObservableProperty] private bool canImport;
    [ObservableProperty] private PrimaryEndpoint? primary;
    public string PrimaryRouteLabel => Primary == null ? "" : Language["Route." + Primary.Route];
    [ObservableProperty] private string? profileNotice;
    [ObservableProperty] private string? profileError;

    // The running host owns a manager with the same write gate as its key pool, so it is preferred.
    private ProfileManager Manager => _server.RunningServices?.GetService<ProfileManager>() ?? _profiles;

    partial void OnPageChanged(int value)
    {
        if (value == (int)DesktopPage.Profiles && !_closed) _ = LoadProfilesAsync();
        if (value == (int)DesktopPage.History && !_closed) _ = History.RefreshAsync();
        if (value == (int)DesktopPage.Statistics && !_closed) _ = Statistics.RefreshAsync();
        if (value == (int)DesktopPage.Activity && !_closed) _ = Journal.RefreshAsync();
        if (value == (int)DesktopPage.Settings && !_closed)
        {
            _ = RefreshStartupAsync();
            _ = HostSettings.LoadHostAsync();
        }
        else HostSettings.DetachHost();
    }

    private static bool IsReadFailure(Exception ex) => ex is IOException or InvalidDataException
        or UnauthorizedAccessException or CryptographicException or JsonException or FormatException
        or ArgumentException or PlatformNotSupportedException or NotSupportedException;

    internal Task LoadProfilesAsync()
    {
        ProfileNotice = ProfileError = null;
        ProfilesLoading = true;
        return _loading = LoadProfilesAsync(++_loadTicket);
    }

    private async Task LoadProfilesAsync(int ticket)
    {
        ProfileSettings[]? saved = null;
        try { saved = await Task.Run(() => _profiles.Read().Select(p => p.Settings).ToArray()); }
        catch (Exception ex) when (IsReadFailure(ex)) { }
        if (ticket != _loadTicket || _closed) return;
        _saved = saved ?? [];
        ProfilesUnreadable = saved == null;
        BuildProfiles();
        ProfilesLoading = false;
    }

    private void BuildProfiles()
    {
        var live = _server.RunningServices?.GetService<AdapterProfile[]>() ?? [];
        var running = Running;
        var items = _saved.Take(100).Select(s =>
        {
            var pending = running && ProfileManager.RestartPending(s, live);
            return new ProfileItem(s.Identity, s.Label, s.Url, s.UpstreamBaseUrl,
                $"{Language["Route." + s.RouteMode]} · {s.Compatibility} · {s.Quota} · {this["ProfileKeys"]} {s.KeyEnvs.Length} · {s.Selection}",
                s.Enabled, pending, this[s.Enabled ? "ProfileDisable" : "ProfileEnable"], running && !pending, s.RouteMode);
        }).ToArray();
        if (!items.SequenceEqual(Profiles)) Profiles = items;
        RestartPending = running && !ProfilesUnreadable && ProfileManager.RestartPending(_saved, live);
        CanImport = running && !ProfilesUnreadable && live.Length == 0 && _saved.Length == 0;
        Primary = CanImport && _server.RunningServices is { } services && _server.Settings is { } settings
            ? ReadPrimary(services, settings) : null;
        OnPropertyChanged(nameof(PrimaryRouteLabel));
    }

    private static PrimaryEndpoint ReadPrimary(IServiceProvider services, ConsoleSettingsService settings)
    {
        var options = services.GetRequiredService<IOptions<OpenCodeAdapterOptions>>().Value;
        return new(options.ApiBaseUrl, options.UpstreamBaseUrl, settings.Current.PrimaryRouteMode);
    }

    [RelayCommand]
    private Task EditPrimaryRouteAsync() => ExecuteAsync(async () =>
    {
        if (!CanImport || !NoProfiles || !Running || _server.RunningServices is not { } services ||
            _server.Settings is not { } settings) return;
        ProfileNotice = ProfileError = null;
        var endpoint = ReadPrimary(services, settings);
        var saved = ShowPrimaryEditor(endpoint, async mode =>
        {
            if (_closed || services != _server.RunningServices || ReadPrimary(services, settings) != endpoint ||
                mode is not (RouteMode.Direct or RouteMode.AdapterHost))
                return new OperationResult(OperationStatus.Failed);
            try
            {
                // Change just the shared route, never create a profile or rewrite the credential pair.
                await Task.Run(() => settings.SetPrimaryRouteModeAsync(mode, _closing.Token), _closing.Token);
                return new OperationResult(OperationStatus.Saved);
            }
            catch (OperationCanceledException) when (_closing.IsCancellationRequested)
            {
                return new OperationResult(OperationStatus.Failed);
            }
            catch (Exception ex) when (IsReadFailure(ex) || ex is InvalidOperationException)
            {
                return new OperationResult(OperationStatus.Failed);
            }
        });
        await LoadProfilesAsync();
        if (saved && Primary != null) ProfileNotice = this["Primary.Saved"];
    });

    [RelayCommand]
    private Task OpenPoolAsync(string identity) => ExecuteAsync(async () =>
    {
        if (ProfilesLoading || ProfilesUnreadable || _server.RunningServices is not { } services ||
            !Profiles.Any(p => p.Identity == identity && p.PoolAvailable)) return;
        var live = services.GetRequiredService<AdapterProfile[]>();
        var index = Array.FindIndex(live, p => p.Settings.Identity == identity);
        if (index < 0) return;
        // The modal window keeps the host alive. Pool writes replace the live array entry.
        ShowPool(new PoolViewModel(Language, Manager, () => Volatile.Read(ref live[index]),
            services.GetRequiredService<IProviderChecks>()));
        await LoadProfilesAsync();
    });

    [RelayCommand]
    private Task OpenModelsAsync(string? identity) => ExecuteAsync(() =>
    {
        if (ProfilesLoading || ProfilesUnreadable || !Running || _server.RunningServices is not { } services)
            return Task.CompletedTask;
        if (identity == null && CanImport && NoProfiles && _server.Settings is { } settings)
        {
            var endpoint = ReadPrimary(services, settings);
            if (endpoint.Route is not (RouteMode.Direct or RouteMode.AdapterHost))
            {
                ProfileError = Language["Route.Invalid"];
                return Task.CompletedTask;
            }
            var primary = new ProfileItem("", this["Primary.Title"], endpoint.Url, endpoint.Upstream,
                "", true, false, "", false, endpoint.Route);
            ShowModels(new ModelsViewModel(Language, [primary], primary, (_, token) =>
                ProfileModels.LoadPrimaryAsync(services.GetRequiredService<IOptions<OpenCodeAdapterOptions>>().Value,
                    services.GetRequiredService<CredentialService>(), token)));
            return Task.CompletedTask;
        }
        var choices = Profiles.Where(p => p.ModelsAvailable).ToArray();
        var selected = choices.FirstOrDefault(p => p.Identity == identity);
        if (selected == null) return Task.CompletedTask;
        var live = services.GetRequiredService<AdapterProfile[]>();
        ShowModels(new ModelsViewModel(Language, choices, selected, (id, token) =>
        {
            var profile = live.First(p => p.Settings.Identity == id);
            return ProfileModels.LoadAsync(profile, token);
        }));
        return Task.CompletedTask;
    });

    internal Task<HostConnectionService?> ProfileHostAsync() => Task.Run(() =>
        _server.RunningServices?.GetService<HostConnectionService>(), _closing.Token);

    // The profile dialog already owns the Desktop command gate. Use a separate draft, not the Ctrl+4 fields.
    internal HostSettingsViewModel CreateHostEditor(Func<string, bool> confirm) =>
        new(_server, _closing.Token, confirm, work => work());

    internal CancellationToken ClosingToken => _closing.Token;

    private string SavedNotice => !Running ? this["ProfileSaved"] :
        Language[RestartPending ? "Profiles.Restart" : "Configuration.Saved"];

    private Task ChangeProfilesAsync(Func<Task<OperationResult?>> change) => ExecuteAsync(async () =>
    {
        ProfileNotice = ProfileError = null;
        if (ProfilesUnreadable || ProfilesLoading) return;
        var outcome = await change();
        await LoadProfilesAsync();
        if (ProfilesUnreadable || outcome is not { } result) return;
        if (result.Succeeded) ProfileNotice = SavedNotice;
        else ProfileError = this[result.Status == OperationStatus.InvalidProfile ? "ProfileFailed" : "ProfileWriteFailed"];
    });

    [RelayCommand]
    private Task ImportProfileAsync() => ChangeProfilesAsync(async () =>
    {
        if (_server.RunningServices is not { } services) return null;
        var credentials = services.GetRequiredService<CredentialService>();
        var legacy = services.GetRequiredService<IOptions<OpenCodeAdapterOptions>>().Value;
        var manager = Manager;
        var route = services.GetRequiredService<ConsoleSettingsService>().Current.PrimaryRouteMode;
        return await Task.Run(() => manager.Import(credentials, legacy, route));
    });

    [RelayCommand]
    private Task ToggleProfileAsync(string identity) => ChangeProfilesAsync(async () =>
    {
        var manager = Manager;
        return await Task.Run(() => manager.Toggle(identity));
    });

    [RelayCommand]
    private Task DeleteProfileAsync(string identity) => ChangeProfilesAsync(async () =>
    {
        var item = Profiles.FirstOrDefault(p => p.Identity == identity);
        if (item == null || !Confirm(_server.Language.Format("Desktop.ProfileDeleteConfirm", item.Label))) return null;
        var manager = Manager;
        return await Task.Run(() => manager.Delete(identity));
    });

    [RelayCommand]
    private Task EditProfileAsync(string? identity) => ExecuteAsync(async () =>
    {
        ProfileNotice = ProfileError = null;
        if (ProfilesUnreadable || ProfilesLoading) return;
        var old = _saved.FirstOrDefault(s => s.Identity == identity);
        if (identity != null && old == null) return;
        var manager = Manager;
        var saved = ShowEditor(old, (edit, secret) => Task.Run(() =>
        {
            if (old != null && edit.RouteMode is { } route && route != old.RouteMode &&
                edit == (ProfileEdit.From(old) with { RouteMode = route }) &&
                !ProfileManager.RestartPending(old, _server.RunningServices?.GetService<AdapterProfile[]>() ?? []))
                return manager.SetRouteMode(old.Identity, route);
            return manager.Save(old?.Identity, edit, secret);
        }));
        await LoadProfilesAsync();
        if (saved && !ProfilesUnreadable) ProfileNotice = SavedNotice;
    });

    [RelayCommand]
    private void CopyProfileUrl(string url)
    {
        ProfileNotice = ProfileError = null;
        try
        {
            WriteClipboard(url);
            ProfileNotice = this["ProfileCopied"];
        }
        catch (ExternalException) { ProfileError = this["ClipboardError"]; }
    }

    [RelayCommand]
    private Task CopyProfileKeyAsync(string identity) => ExecuteAsync(async () =>
    {
        ProfileNotice = ProfileError = null;
        if (!Confirm(_server.Language["Connection.Clipboard"])) return;
        try
        {
            var key = await Task.Run(() =>
                _profiles.Read().FirstOrDefault(p => p.Settings.Identity == identity)?.LocalKey);
            if (key == null) ProfileError = this["ProfilesUnreadable"];
            else
            {
                WriteClipboard(key);
                ProfileNotice = _server.Language["Connection.Copied"];
            }
        }
        catch (ExternalException) { ProfileError = this["ClipboardError"]; }
        catch (Exception ex) when (IsReadFailure(ex)) { ProfileError = this["ProfilesUnreadable"]; }
    });
}
