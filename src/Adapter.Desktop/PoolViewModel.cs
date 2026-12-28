using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Localization;
using OpenCodeGoAdapter.Proxy;

namespace Adapter.Desktop;

// A pool always belongs to the running profile. Only public labels and counters reach WPF.
internal sealed partial class PoolViewModel(LocalizationService language, ProfileManager manager,
    Func<AdapterProfile> current, IHttpClientFactory clients) : ObservableObject
{
    private const int PageSize = 20;
    private int _slot;
    private ProfileSettings Settings => current().Settings;
    private int First => _slot / PageSize * PageSize;
    private int End => Math.Min(First + PageSize, Settings.KeyEnvs.Length);
    private bool Disabled => Settings.DisabledKeys.Contains(Settings.KeyEnvs[_slot]);

    public string this[string key] => language["Desktop." + key];
    public string Label => Settings.Label;
    public string Mode => Settings.Selection.ToString();
    public string ModeHint => this["Pool" + Mode];
    public string ToggleLabel => this[Disabled ? "ProfileEnable" : "ProfileDisable"];
    public bool CanSelect => !Disabled;
    public bool CanMove => _slot > 0;
    public bool CanRefresh => Settings.Quota == QuotaSource.Go && Settings.Enabled && !Disabled;
    public bool HasPrevious => First > 0;
    public bool HasNext => End < Settings.KeyEnvs.Length;
    public string Range => language.Format("Desktop.PoolPage", First + 1, End, Settings.KeyEnvs.Length);
    public string Alias => Settings.Aliases.GetValueOrDefault(Settings.KeyEnvs[_slot]) ?? "";
    public int Position => _slot - First;
    public string Cancel => language["Common.Cancel"];
    public string Save => language["Common.Save"];
    public string[] Choices
    {
        get
        {
            var s = Settings;
            return Enumerable.Range(First, End - First).Select(i =>
            {
                var id = s.KeyEnvs[i];
                var label = s.Aliases.TryGetValue(id, out var alias) ? $"#{i + 1}   {alias}" : $"#{i + 1}";
                if (s.DisabledKeys.Contains(id)) return label + "  ·  " + this["ProfileOff"];
                return id == s.SelectedKey ? label + "  ·  " + Mode : label;
            }).ToArray();
        }
    }

    [ObservableProperty] private long attempts;
    [ObservableProperty] private int active;
    [ObservableProperty] private long errors;
    [ObservableProperty] private long limited;
    [ObservableProperty] private string cooldown = "";
    [ObservableProperty] private string tokens = "";
    [ObservableProperty] private string quota = "";
    [ObservableProperty] private string notice = "";
    [ObservableProperty] private string error = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Ready))] private bool busy;
    public bool Ready => !Busy;

    internal void Select(int position) => SetSlot(First + position);
    internal void Page(int direction) => SetSlot(First + direction * PageSize);

    private void SetSlot(int index)
    {
        _slot = Math.Clamp(index, 0, Settings.KeyEnvs.Length - 1);
        Error = Notice = "";
        OnPropertyChanged(string.Empty);
        Refresh();
    }

    internal void Refresh()
    {
        var stats = current().Keys[_slot].Usage();
        Attempts = stats.Attempts;
        Active = stats.Active;
        Errors = stats.Errors;
        Limited = stats.RateLimited;
        Tokens = language.Format("Desktop.PoolTokens", stats.InputTokens, stats.OutputTokens);
        var seconds = Math.Ceiling((stats.AvailableAt - DateTimeOffset.UtcNow).TotalSeconds);
        Cooldown = seconds > 0 ? language.Format("Desktop.PoolSeconds", seconds) : "–";
        var text = language["Profiles.Unknown"];
        if (stats.Quota is { } snapshot)
        {
            var lines = snapshot.Windows.Select(w =>
            {
                var unit = this[char.ToUpperInvariant(w.Name[0]) + w.Name[1..]];
                var value = w.Name is "rolling" or "weekly" or "monthly" ? $"{w.Remaining}%" :
                    $"{w.Remaining:N0} / {w.Total?.ToString("N0") ?? "?"}";
                var reset = DateTimeOffset.TryParse(w.Reset, out var at) ? at.LocalDateTime.ToString("g") : w.Reset;
                return $"{unit}: {value}" + (reset == null ? "" : $"  ·  {reset}");
            });
            text = string.Join(Environment.NewLine, lines) + Environment.NewLine +
                language.Format("Desktop.PoolUpdated", snapshot.CheckedAt.LocalDateTime.ToString("G"));
        }
        Quota = stats.Stale ? text + "  ·  " + this["Stale"] : text;
    }

    internal async Task<bool> ChangeAsync(PoolAction action, Func<string, bool> confirm,
        string? alias = null, string? secret = null)
    {
        if (Busy) return false;
        var s = Settings;
        if (action is PoolAction.Delete or PoolAction.Replace && !confirm(language.Format(
                action == PoolAction.Delete ? "Desktop.PoolDeleteConfirm" : "Desktop.PoolReplaceConfirm",
                s.Alias(_slot)))) return false;
        var id = s.KeyEnvs[_slot];
        Busy = true;
        Error = "";
        Notice = this["PoolSaving"];
        try
        {
            var result = await Task.Run(() => manager.ChangePool(s.Identity, id, action, alias, secret));
            if (!result.Succeeded)
            {
                Notice = "";
                Error = this[result.Status == OperationStatus.InvalidProfile ? "PoolFailed" : "ProfileWriteFailed"];
                return false;
            }
            SetSlot(action switch
            {
                PoolAction.Add => Settings.KeyEnvs.Length - 1,
                PoolAction.MoveFirst => 0,
                _ => _slot
            });
            Notice = language["Configuration.Saved"];
            return true;
        }
        finally { Busy = false; }
    }

    internal async Task RefreshGoAsync(CancellationToken token)
    {
        if (!CanRefresh || Busy) return;
        Busy = true;
        Error = "";
        Notice = this["PoolRefreshing"];
        var key = current().Keys[_slot];
        try
        {
            await Task.Run(async () =>
            {
                using var client = clients.CreateClient(OpenCodeProxyService.HttpClientName);
                client.MaxResponseContentBufferSize = 65536;
                await key.RefreshGoAsync(client, token);
            }, token);
            Refresh();
            if (key.Usage().Stale) Error = this["PoolStale"];
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { Notice = ""; Busy = false; }
    }
}
