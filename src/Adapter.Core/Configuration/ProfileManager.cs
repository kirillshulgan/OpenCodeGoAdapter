using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Proxy;

namespace OpenCodeGoAdapter.Configuration;

public enum PoolAction { Auto, Priority, Pin, Toggle, MoveFirst, Delete, Add, Replace, Rename }

public sealed record ProfileEdit(string Name, string Url, string UpstreamBaseUrl,
    ClientMode Compatibility, QuotaSource Quota, int RequestTimeoutMinutes, int CooldownSeconds,
    RouteMode? RouteMode = null)
{
    // Older editors omit RouteMode. They must preserve the stored value, not force Direct.
    public static ProfileEdit From(ProfileSettings profile) => new(profile.Name, profile.Url,
        profile.UpstreamBaseUrl, profile.Compatibility, profile.Quota, profile.RequestTimeoutMinutes,
        profile.CooldownSeconds, profile.RouteMode);
}

/// <summary>All writes are serialized. Listener changes take effect after restart, pool changes immediately.</summary>
public sealed class ProfileManager(ApplicationPaths paths, ProfileStore store, AdapterProfile[] live)
{
    private readonly object _gate = new();

    public AdapterProfile[] Read() => AdapterProfiles.Load(paths);

    /// <summary>Listener and provider changes require restart. Pools and route-only changes apply live.</summary>
    public static bool RestartPending(ProfileSettings saved, IReadOnlyList<AdapterProfile> running)
    {
        var current = running.FirstOrDefault(p => p.Settings.Identity == saved.Identity)?.Settings;
        return current == null || current.Url != saved.Url || current.UpstreamBaseUrl != saved.UpstreamBaseUrl ||
            current.Name != saved.Name || current.Enabled != saved.Enabled || current.RouteMode != saved.RouteMode ||
            current.Compatibility != saved.Compatibility || current.Quota != saved.Quota ||
            current.RequestTimeoutMinutes != saved.RequestTimeoutMinutes ||
            current.CooldownSeconds != saved.CooldownSeconds || current.LocalKeyEnv != saved.LocalKeyEnv;
    }

    /// <summary>True when a restart would change the set of profiles or any field that is not applied live.</summary>
    public static bool RestartPending(IReadOnlyList<ProfileSettings> saved, IReadOnlyList<AdapterProfile> running) =>
        saved.Count != running.Count || saved.Any(s => RestartPending(s, running));

    private OperationResult ChangeProfiles(Action<List<ProfileSettings>, Dictionary<string, string>> change)
    {
        lock (_gate)
            return OperationResult.Execute(() =>
            {
                var all = Read().Select(p => p.Settings).ToList();
                var pending = new Dictionary<string, string>();
                change(all, pending);
                store.Save(all.ToArray(), pending);
            }, OperationStatus.RestartRequired, OperationStatus.InvalidProfile);
    }

    public OperationResult Import(CredentialService credentials, OpenCodeAdapterOptions legacy, RouteMode primaryRoute) =>
        ChangeProfiles((all, pending) =>
        {
            if (all.Count != 0 || !credentials.TryGetPair(out var local, out var upstream))
                throw new InvalidDataException();
            all.Add(new ProfileSettings
            {
                Id = "legacy", Name = "OpenCode Go", Url = legacy.ApiBaseUrl, RouteMode = primaryRoute,
                UpstreamBaseUrl = legacy.UpstreamBaseUrl, Compatibility = ClientMode.Copilot,
                RequestTimeoutMinutes = legacy.RequestTimeoutMinutes,
                LocalKeyEnv = credentials.LocalFromEnvironment ? "OpenCodeAdapter__AdapterKey" :
                    ProfileStore.AddSecret(pending, local),
                KeyEnvs = [credentials.UpstreamFromEnvironment ? "OpenCodeAdapter__UpstreamApiKey" :
                    ProfileStore.AddSecret(pending, upstream)]
            });
        });

    // Publish only after the atomic file replacement. In-flight requests retain the previous profile.
    public OperationResult SetRouteMode(string identity, RouteMode mode)
    {
        lock (_gate)
            return OperationResult.Execute(() =>
            {
                var saved = Read().Select(p => p.Settings).ToArray();
                var index = Array.FindIndex(saved, s => s.Identity == identity);
                if (index < 0) throw new InvalidDataException();
                var active = Array.FindIndex(live, p => p.Settings.Identity == identity);
                if (active >= 0 && (live[active].Settings.Url != saved[index].Url ||
                    live[active].Settings.UpstreamBaseUrl != saved[index].UpstreamBaseUrl))
                    throw new InvalidDataException();
                saved[index] = saved[index] with { RouteMode = mode };
                store.Save(saved, []);
                if (active < 0) return;
                var previous = live[active];
                Volatile.Write(ref live[active], new AdapterProfile(previous.Settings with { RouteMode = mode },
                    previous.LocalKey, previous.Keys));
            }, OperationStatus.Saved, OperationStatus.InvalidProfile);
    }

    public OperationResult Toggle(string identity) => ChangeProfiles((all, _) =>
    {
        var index = all.FindIndex(s => s.Identity == identity);
        all[index] = all[index] with { Enabled = !all[index].Enabled };
    });

    public OperationResult Delete(string identity) => ChangeProfiles((all, _) =>
    {
        if (all.RemoveAll(s => s.Identity == identity) != 1) throw new InvalidDataException();
    });

    public OperationResult Save(string? identity, ProfileEdit edit, string? providerKey) =>
        ChangeProfiles((all, pending) =>
        {
            if (!System.Enum.IsDefined(edit.Compatibility) || !System.Enum.IsDefined(edit.Quota))
                throw new InvalidDataException();
            var index = all.FindIndex(s => s.Identity == identity);
            if (identity != null && index < 0) throw new InvalidDataException();
            var draft = index >= 0 ? all[index] : new ProfileSettings
            {
                Id = Guid.NewGuid().ToString("N"), Url = edit.Url, UpstreamBaseUrl = edit.UpstreamBaseUrl,
                LocalKeyEnv = ProfileStore.AddSecret(pending, CredentialService.GenerateLocalKey()), KeyEnvs = []
            };
            if (index < 0 || draft.UpstreamBaseUrl != edit.UpstreamBaseUrl)
            {
                var id = ProfileStore.AddSecret(pending, providerKey ?? "");
                draft = draft with { KeyEnvs = [id], DisabledKeys = [], Aliases = [],
                    Selection = KeyMode.Auto, SelectedKey = null };
            }
            draft = draft with
            {
                Name = edit.Name, Url = edit.Url, UpstreamBaseUrl = edit.UpstreamBaseUrl,
                RouteMode = edit.RouteMode ?? draft.RouteMode,
                Compatibility = edit.Compatibility, Quota = edit.Quota,
                RequestTimeoutMinutes = edit.RequestTimeoutMinutes, CooldownSeconds = edit.CooldownSeconds
            };
            if (index < 0) all.Add(draft);
            else all[index] = draft;
        });

    public OperationResult ChangePool(string identity, string keyId, PoolAction action,
        string? alias = null, string? secret = null)
    {
        lock (_gate)
            return OperationResult.Execute(() =>
            {
                var index = Array.FindIndex(live, p => p.Settings.Identity == identity);
                if (index < 0) throw new InvalidDataException();
                var draft = live[index].Settings;
                var refs = draft.KeyEnvs.ToList();
                var slot = refs.IndexOf(keyId);
                if (slot < 0) throw new InvalidDataException();
                var pending = new Dictionary<string, string>();
                var aliases = new Dictionary<string, string>(draft.Aliases);
                var disabled = draft.DisabledKeys.ToHashSet();
                if (action is PoolAction.Add or PoolAction.Replace or PoolAction.Rename)
                {
                    alias = alias?.Trim();
                    // Aliases are stored in plaintext and shown by both clients.
                    if (string.IsNullOrEmpty(alias) || alias == secret ||
                        live.Any(p => p.LocalKey == alias || p.Keys.Any(k => k.Secret == alias)))
                        throw new InvalidDataException();
                }
                switch (action)
                {
                    case PoolAction.Rename:
                        aliases[keyId] = alias!;
                        break;
                    case PoolAction.Auto:
                        draft = draft with { Selection = KeyMode.Auto, SelectedKey = null };
                        break;
                    case PoolAction.Priority:
                    case PoolAction.Pin:
                        draft = draft with { Selection = action == PoolAction.Priority ? KeyMode.Priority : KeyMode.Pinned,
                            SelectedKey = keyId };
                        break;
                    case PoolAction.Toggle:
                        if (!disabled.Remove(keyId)) disabled.Add(keyId);
                        break;
                    case PoolAction.MoveFirst:
                        refs.RemoveAt(slot);
                        refs.Insert(0, keyId);
                        break;
                    case PoolAction.Delete:
                        refs.RemoveAt(slot);
                        aliases.Remove(keyId);
                        disabled.Remove(keyId);
                        if (draft.SelectedKey == keyId)
                            draft = draft with { SelectedKey = null, Selection = KeyMode.Auto };
                        break;
                    case PoolAction.Add:
                    case PoolAction.Replace:
                        var next = ProfileStore.AddSecret(pending, secret ?? "");
                        if (action == PoolAction.Replace)
                        {
                            aliases.Remove(keyId);
                            if (disabled.Remove(keyId)) disabled.Add(next);
                            if (draft.SelectedKey == keyId) draft = draft with { SelectedKey = next };
                            refs[slot] = next;
                        }
                        else refs.Add(next);
                        aliases[next] = alias!;
                        break;
                    default: throw new InvalidDataException();
                }
                store.UpdatePool(live, index, draft with
                {
                    KeyEnvs = refs.ToArray(), DisabledKeys = disabled.ToArray(), Aliases = aliases
                }, pending);
            }, OperationStatus.Saved, OperationStatus.InvalidProfile);
    }

    public static async Task RefreshQuotaAsync(AdapterProfile profile, IProviderChecks checks,
        CancellationToken token, int? slot = null)
    {
        var settings = profile.Settings;
        if (!settings.Enabled || settings.Quota != QuotaSource.Go ||
            settings.RouteMode is not (RouteMode.Direct or RouteMode.AdapterHost)) return;
        var keys = profile.Keys.Where((key, i) => (slot == null || slot == i) &&
            !settings.DisabledKeys.Contains(settings.KeyEnvs[i]) &&
            CredentialService.IsValidPair(profile.LocalKey, key.Secret)).ToArray();
        if (keys.Length == 0) return;
        token.ThrowIfCancellationRequested();
        var read = checks.Capture(settings.RouteMode, HostOperation.GoUsage);
        await Task.WhenAll(keys.Select(key => key.RefreshGoAsync(read, token)));
    }
}
