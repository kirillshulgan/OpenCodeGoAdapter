using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.Localization;
using OpenCodeGoAdapter.Proxy;

namespace Adapter.Desktop;

public sealed partial class HostSettingsViewModel : ObservableObject
{
    private readonly AdapterServer? _server;
    private readonly IServiceProvider? _startup;
    private readonly PrimaryEndpoint? _primary;
    private IServiceProvider? Services => _startup ??
        (_server?.Snapshot.State == ServerState.Running ? _server.RunningServices : null);
    private readonly CancellationToken _closing;
    private readonly Func<string, bool> _confirm;
    private readonly Func<Func<Task>, Task> _execute;
    private LocalizationService Language { get; }
    public string this[string key] => Language["Desktop." + key];

    internal HostSettingsViewModel(AdapterServer server, CancellationToken closing,
        Func<string, bool> confirm, Func<Func<Task>, Task> execute)
    {
        _server = server;
        Language = server.Language;
        _closing = closing;
        _confirm = confirm;
        _execute = execute;
    }

    // A candidate host has no listener yet. Its validated adapter options require the missing keys.
    internal HostSettingsViewModel(IServiceProvider startup, PrimaryEndpoint primary,
        CancellationToken closing, Func<string, bool> confirm)
    {
        _startup = startup;
        _primary = primary;
        Language = startup.GetRequiredService<LocalizationService>();
        _closing = closing;
        _confirm = confirm;
        _execute = work => work();
    }

    internal void Translate()
    {
        OnPropertyChanged("Item[]");
        OnPropertyChanged(nameof(HostNotice));
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanEditHost)), NotifyPropertyChangedFor(nameof(CanSaveHost))]
    private bool busy;
    private HostConnectionService? _host;
    private HostConnection? _verified;
    private CancellationTokenSource? _hostOperation;
    private int _hostTicket;
    private string _hostStatus = "Stopped";
    private HostOperation? _denied;
    internal Action ClearDeviceField { get; set; } = () => { };

    [ObservableProperty] private string hostAddress = "";
    [ObservableProperty] private bool hostError;
    public bool CanEditHost => !Busy && _hostOperation == null && !_closing.IsCancellationRequested &&
        Services != null && _host is { ReadFailed: false };
    public bool CanSaveHost => CanEditHost && _verified != null && _verified != _host?.Current;
    public bool CanCancelHost => _host is { ReadFailed: false };
    public string HostNotice => this["Host." + _hostStatus] +
        (_denied is { } operation ? " " + this["Host." + operation] : "");

    private void HostStatus(string status, bool error = false, HostOperation? operation = null)
    {
        _hostStatus = status;
        _denied = operation;
        HostError = error;
        OnPropertyChanged(nameof(HostNotice));
        OnPropertyChanged(nameof(CanEditHost));
        OnPropertyChanged(nameof(CanSaveHost));
        OnPropertyChanged(nameof(CanCancelHost));
    }

    internal async Task LoadHostAsync()
    {
        if (Services is not { } services) return;
        var ticket = ++_hostTicket;
        HostStatus("Loading");
        // Resolve lazily: opening the other pages must not touch the DPAPI file.
        HostConnectionService service;
        try { service = await Task.Run(services.GetRequiredService<HostConnectionService>); }
        catch (ObjectDisposedException) { return; }
        if (_closing.IsCancellationRequested || ticket != _hostTicket || services != Services) return;
        _host = service;
        CancelHost();
    }

    internal void DetachHost()
    {
        _host = null;
        CancelHost();
    }

    internal void CancelHost()
    {
        ++_hostTicket;
        _hostOperation?.Cancel();
        _verified = null;
        HostAddress = _host?.Current?.Address.GetLeftPart(UriPartial.Authority) ?? "";
        ClearDeviceField();
        HostStatus(_host == null ? "Stopped" : _host.ReadFailed ? "ReadFailed" :
            _host.Current == null ? "Empty" : "Configured", _host?.ReadFailed == true);
    }

    partial void OnHostAddressChanged(string value)
    {
        // A pasted credential must never follow an edit to another origin.
        ClearDeviceField();
        HostEdited();
    }

    internal void HostEdited()
    {
        if (_host == null) return;
        ++_hostTicket;
        _hostOperation?.Cancel();
        _verified = null;
        HostStatus("Edited");
    }

    internal Task CheckHostAsync(string token)
    {
        if (!CanEditHost) return Task.CompletedTask;
        _verified = null;
        Uri address;
        try { address = HostConnection.ParseAddress(HostAddress.Trim()); }
        catch (InvalidDataException) { HostStatus("AddressInvalid", true); return Task.CompletedTask; }
        var saved = _host!.Current;
        if (token.Length == 0 && saved != null && address != saved.Address)
        {
            HostStatus("NewTokenRequired", true);
            return Task.CompletedTask;
        }
        HostConnection draft;
        try
        {
            draft = token.Length == 0 && saved != null ? saved : HostConnection.Create(address.AbsoluteUri, token);
        }
        catch (InvalidDataException) { HostStatus("TokenInvalid", true); return Task.CompletedTask; }
        return RunHostAsync(draft, false, []);
    }

    internal Task SaveHostAsync()
    {
        if (!CanSaveHost || _verified is not { } draft || Services is not { } services)
            return Task.CompletedTask;
        var affected = new List<string>();
        var permissions = new List<HostPermission>();
        void Include(string local, string upstream, bool quota)
        {
            affected.Add(local);
            permissions.AddRange(HostPermission.ForEndpoint(new Uri(upstream), quota));
        }
        if (_primary != null)
        {
            if (_primary.Route == RouteMode.AdapterHost)
                Include(_primary.Url, _primary.Upstream, false);
        }
        else
        {
            var options = services.GetRequiredService<IOptions<OpenCodeAdapterOptions>>().Value;
            if (options.Profiles.Length == 0 && _server!.Settings!.Current.PrimaryRouteMode == RouteMode.AdapterHost)
                Include(options.ApiBaseUrl, options.UpstreamBaseUrl, false);
            foreach (var profile in options.Profiles)
                if (profile.Settings is { Enabled: true, RouteMode: RouteMode.AdapterHost } p)
                    Include(p.Url, p.UpstreamBaseUrl, p.Quota == QuotaSource.Go);
        }

        var endpoints = affected.Count == 0 ? this["Host.None"] : string.Join("\n", affected);
        if (!_confirm(Language.Format("Desktop.Host.Trust", draft.Address.Authority, endpoints)) ||
            !CanSaveHost || _verified != draft) return Task.CompletedTask;
        return RunHostAsync(draft, true, permissions.Distinct().ToArray());
    }

    private Task RunHostAsync(HostConnection draft, bool save, HostPermission[] permissions) => _execute(async () =>
    {
        var service = _host!;
        var ticket = ++_hostTicket;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_closing);
        _hostOperation = operation;
        HostStatus(save ? "Saving" : "Checking");
        try
        {
            var result = await Task.Run(() => save
                ? service.SaveWhenIdleAsync(draft, permissions, operation.Token)
                : service.CheckAsync(draft, [], operation.Token), operation.Token);
            if (_closing.IsCancellationRequested || ticket != _hostTicket) return;
            if (result.Status != HostCheckStatus.Success)
            {
                if (result.Status != HostCheckStatus.ActiveRequests) _verified = null;
                HostStatus(result.Status.ToString(), true, result.Operation);
            }
            else if (save)
            {
                _hostOperation = null;
                CancelHost();
                HostStatus("Saved");
            }
            else
            {
                _verified = draft;
                HostStatus("Verified");
            }
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        finally
        {
            _hostOperation = null;
            OnPropertyChanged(nameof(CanEditHost));
            OnPropertyChanged(nameof(CanSaveHost));
        }
    });
}
