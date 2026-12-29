using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenCodeGoAdapter.Credentials;

namespace OpenCodeGoAdapter.Configuration;

// Publish the new manifest after its referenced secrets exist.
public sealed class ProfileStore(ApplicationPaths paths)
{
    private const string Prefix = "dpapi_";
    private string Manifest => Path.Combine(paths.DirectoryPath, "profiles.json");
    private string SecretPath(string id) => Path.Combine(paths.DirectoryPath, id + ".bin");

    private static bool IsStored(string id) => id.StartsWith(Prefix, StringComparison.Ordinal) &&
        Guid.TryParseExact(id.AsSpan(Prefix.Length), "N", out _);

    internal string? Lookup(string id)
    {
        if (!IsStored(id)) return Environment.GetEnvironmentVariable(id);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var plain = ProtectedData.Unprotect(File.ReadAllBytes(SecretPath(id)),
            Encoding.UTF8.GetBytes(id), DataProtectionScope.CurrentUser);
        try { return Encoding.UTF8.GetString(plain); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public static string AddSecret(Dictionary<string, string> pending, string value)
    {
        if (!CredentialService.IsValid(value)) throw new InvalidDataException();
        var id = Prefix + Guid.NewGuid().ToString("N");
        pending.Add(id, value);
        return id;
    }

    public AdapterProfile[] Save(ProfileSettings[] settings, Dictionary<string, string> pending)
    {
        if (settings.Any(s => s is null || s.RouteMode is not (RouteMode.Direct or RouteMode.AdapterHost)))
            throw new InvalidDataException("Invalid profile route.");
        var next = AdapterProfiles.Create(settings,
            id => pending.TryGetValue(id, out var value) ? value : Lookup(id));
        var old = AdapterProfiles.Load(paths);
        var refs = settings.SelectMany(s => s.KeyEnvs.Append(s.LocalKeyEnv)).ToHashSet();
        var temporary = Manifest + "." + Guid.NewGuid().ToString("N") + ".tmp";
        Directory.CreateDirectory(paths.DirectoryPath);
        var created = new List<string>();
        try
        {
            foreach (var (id, value) in pending)
            {
                if (!refs.Contains(id)) continue;
                if (!IsStored(id) || !OperatingSystem.IsWindows()) throw new InvalidDataException();
                var plain = Encoding.UTF8.GetBytes(value);
                try
                {
                    var cipher = ProtectedData.Protect(plain, Encoding.UTF8.GetBytes(id), DataProtectionScope.CurrentUser);
                    using var file = new FileStream(SecretPath(id), FileMode.CreateNew, FileAccess.Write);
                    created.Add(SecretPath(id));
                    file.Write(cipher);
                    file.Flush(true);
                }
                finally { CryptographicOperations.ZeroMemory(plain); }
            }
            File.WriteAllText(temporary, JsonSerializer.Serialize(new { SchemaVersion = 2, Profiles = settings },
                AdapterProfiles.Json));
            File.Move(temporary, Manifest, true);
        }
        catch
        {
            foreach (var file in created) File.Delete(file);
            throw;
        }
        finally { File.Delete(temporary); }

        foreach (var id in old.SelectMany(p => p.Settings.KeyEnvs.Append(p.Settings.LocalKeyEnv))
                     .Where(IsStored).Except(refs))
        {
            try { File.Delete(SecretPath(id)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return next;
    }

    public void UpdatePool(AdapterProfile[] live, int index, ProfileSettings draft, Dictionary<string, string> pending)
    {
        var previous = live[index];
        var saved = AdapterProfiles.Load(paths).Select(p => p.Settings).ToArray();
        var target = Array.FindIndex(saved, s => s.Identity == previous.Settings.Identity);
        if (target < 0 || saved[target].UpstreamBaseUrl != previous.Settings.UpstreamBaseUrl)
            throw new InvalidDataException();
        var next = saved[target] with
        {
            KeyEnvs = draft.KeyEnvs, DisabledKeys = draft.DisabledKeys, Selection = draft.Selection,
            SelectedKey = draft.SelectedKey, Aliases = draft.Aliases
        };
        saved[target] = next;
        var updated = Save(saved, pending)[target];
        var keys = updated.Keys.Select(k => previous.Keys.FirstOrDefault(old => old.Secret == k.Secret) ?? k).ToArray();
        Volatile.Write(ref live[index], new AdapterProfile(draft, previous.LocalKey, keys));
    }
}
