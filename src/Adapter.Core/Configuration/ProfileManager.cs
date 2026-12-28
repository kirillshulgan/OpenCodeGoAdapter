using OpenCodeGoAdapter.Credentials;

namespace OpenCodeGoAdapter.Configuration;

public enum PoolAction { Auto, Priority, Pin, Toggle, MoveFirst, Delete, Add, Replace }

public sealed record ProfileEdit(string Name, string Url, string UpstreamBaseUrl,
    ClientMode Compatibility, QuotaSource Quota, int RequestTimeoutMinutes, int CooldownSeconds);

/// <summary>All writes are serialized. Listener changes take effect after restart, pool changes immediately.</summary>
public sealed class ProfileManager(ApplicationPaths paths, ProfileStore store, AdapterProfile[] live)
{
    private readonly object _gate = new();

    public AdapterProfile[] Read() => AdapterProfiles.Load(paths);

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

    public OperationResult Import(CredentialService credentials, OpenCodeAdapterOptions legacy) =>
        ChangeProfiles((all, pending) =>
        {
            if (all.Count != 0 || !credentials.Ready) throw new InvalidDataException();
            all.Add(new ProfileSettings
            {
                Id = "legacy", Name = "OpenCode Go", Url = legacy.ApiBaseUrl,
                UpstreamBaseUrl = legacy.UpstreamBaseUrl, Compatibility = ClientMode.Copilot,
                RequestTimeoutMinutes = legacy.RequestTimeoutMinutes,
                LocalKeyEnv = credentials.LocalFromEnvironment ? "OpenCodeAdapter__AdapterKey" :
                    ProfileStore.AddSecret(pending, credentials.LocalKey),
                KeyEnvs = [credentials.UpstreamFromEnvironment ? "OpenCodeAdapter__UpstreamApiKey" :
                    ProfileStore.AddSecret(pending, credentials.UpstreamKey)]
            });
        });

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
                switch (action)
                {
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
                        aliases[next] = alias ?? "";
                        break;
                    default: throw new InvalidDataException();
                }
                store.UpdatePool(live, index, draft with
                {
                    KeyEnvs = refs.ToArray(), DisabledKeys = disabled.ToArray(), Aliases = aliases
                }, pending);
            }, OperationStatus.Saved, OperationStatus.InvalidProfile);
    }

    public static async Task RefreshQuotaAsync(AdapterProfile profile, HttpClient client, CancellationToken token)
    {
        var settings = profile.Settings;
        if (!settings.Enabled || settings.Quota != QuotaSource.Go) return;
        client.MaxResponseContentBufferSize = 65536;
        await Task.WhenAll(profile.Keys.Where((_, i) => !settings.DisabledKeys.Contains(settings.KeyEnvs[i]))
            .Select(key => key.RefreshGoAsync(client, token)));
    }
}
