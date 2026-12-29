using System.Security.Cryptography;
using System.Text.Json;

namespace OpenCodeGoAdapter.Credentials;

public sealed class CredentialService(CredentialStore store, string? localOverride, string? upstreamOverride)
{
    private static CredentialSettings Empty() => new()
    {
        SchemaVersion = 1,
        Protection = OperatingSystem.IsWindows() ? CredentialProtection.WindowsDpapi : CredentialProtection.PlainText
    };

    private volatile CredentialSettings _saved = Empty();

    public CredentialSettings Saved => _saved;
    public string Location => store.Location;
    public bool LocalFromEnvironment => !string.IsNullOrEmpty(localOverride);
    public bool UpstreamFromEnvironment => !string.IsNullOrEmpty(upstreamOverride);
    public string LocalKey => LocalFromEnvironment ? localOverride! : _saved.AdapterKey ?? "";
    public string UpstreamKey => UpstreamFromEnvironment ? upstreamOverride! : _saved.UpstreamApiKey ?? "";
    public bool Ready => TryGetPair(out _, out _);
    public bool ReadFailed { get; private set; }

    // Read both values from one published snapshot, including during a save or deletion.
    public bool TryGetPair(out string local, out string upstream)
    {
        var saved = _saved;
        local = LocalFromEnvironment ? localOverride! : saved.AdapterKey ?? "";
        upstream = UpstreamFromEnvironment ? upstreamOverride! : saved.UpstreamApiKey ?? "";
        return IsValidPair(local, upstream);
    }

    public static bool IsValidPair(string? local, string? upstream) =>
        IsValid(local) && IsValid(upstream) && local != upstream;

    public static bool IsValid(string? key) =>
        key is { Length: > 0 and <= 4096 } && key.All(c => c is >= '!' and <= '~') &&
        key is not ("your-local-adapter-key" or "your-opencode-api-key");

    public static string GenerateLocalKey() =>
        "local-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    public void Load()
    {
        try
        {
            var data = store.Load();
            if (data != null)
            {
                if ((data.AdapterKey != null && !IsValid(data.AdapterKey)) ||
                    (data.UpstreamApiKey != null && !IsValid(data.UpstreamApiKey)))
                    throw new InvalidDataException();
            }
            _saved = data ?? Empty();
            ReadFailed = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or CryptographicException or JsonException or FormatException or PlatformNotSupportedException)
        {
            // Do not continue with stale file credentials after a failed reload.
            _saved = Empty();
            ReadFailed = true;
        }
    }

    public Configuration.OperationResult TrySave(CredentialSettings draft) =>
        Configuration.OperationResult.Execute(() => Save(draft), Configuration.OperationStatus.Saved,
            Configuration.OperationStatus.InvalidCredentials);

    // Readers see a complete, already persisted snapshot.
    public void Save(CredentialSettings draft)
    {
        if (ReadFailed)
            throw new InvalidOperationException("Unreadable credentials cannot be overwritten.");
        var next = draft with
        {
            AdapterKey = LocalFromEnvironment ? _saved.AdapterKey : draft.AdapterKey,
            UpstreamApiKey = UpstreamFromEnvironment ? _saved.UpstreamApiKey : draft.UpstreamApiKey
        };
        var local = LocalFromEnvironment ? localOverride : next.AdapterKey;
        var upstream = UpstreamFromEnvironment ? upstreamOverride : next.UpstreamApiKey;
        if (!IsValidPair(local, upstream) ||
            (next.AdapterKey != null && next.AdapterKey == next.UpstreamApiKey))
            throw new ArgumentException("Invalid credentials.");
        store.Save(next);
        _saved = next;
    }

    public void Delete()
    {
        store.Delete();
        _saved = _saved with { AdapterKey = null, UpstreamApiKey = null };
        ReadFailed = false;
    }
}
