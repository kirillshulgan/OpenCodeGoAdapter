using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenCodeGoAdapter.Configuration;

namespace OpenCodeGoAdapter.Credentials;

/// <summary>The manifest is the commit point. Only its generation's DPAPI blob is active.</summary>
public sealed class HostConnectionStore(ApplicationPaths paths)
{
    private sealed record Manifest(int SchemaVersion, string Address, Guid TokenRef);
    private static readonly JsonSerializerOptions Json = new()
    {
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private string TokenPath(Guid id) => Path.Combine(paths.DirectoryPath, $"dpapi_host_{id:N}.bin");
    private static byte[] Entropy(Uri address, Guid id) =>
        Encoding.UTF8.GetBytes($"AdapterHost/v1/{id:N}/{address.AbsoluteUri}");

    public HostConnection? Load()
    {
        FileStream manifest;
        try { manifest = File.OpenRead(paths.HostConnectionPath); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        Manifest data;
        using (manifest)
        {
            if (manifest.Length > 8192) throw new InvalidDataException();
            data = JsonSerializer.Deserialize<Manifest>(manifest, Json) ?? throw new InvalidDataException();
        }
        if (data.SchemaVersion != 1 || data.TokenRef == Guid.Empty) throw new InvalidDataException();
        var address = HostConnection.ParseAddress(data.Address);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var file = File.OpenRead(TokenPath(data.TokenRef));
        if (file.Length is < 1 or > 16384) throw new InvalidDataException();
        var cipher = new byte[(int)file.Length];
        file.ReadExactly(cipher);
        var plain = ProtectedData.Unprotect(cipher, Entropy(address, data.TokenRef), DataProtectionScope.CurrentUser);
        try { return HostConnection.Restore(data.Address, Encoding.ASCII.GetString(plain), data.TokenRef); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public void Save(HostConnection next, HostConnection? previous, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (previous != null && (next.Revision == previous.Revision || next.ReusesTokenOnDifferentHost(previous)))
            throw new InvalidDataException();
        var id = next.Revision;
        var manifest = new Manifest(1, next.Address.AbsoluteUri, id);
        var temporary = $"{paths.HostConnectionPath}.{id:N}.tmp";
        var secretPath = TokenPath(id);
        Directory.CreateDirectory(paths.DirectoryPath);
        var created = false;
        var staged = false;
        try
        {
            using (var file = new FileStream(secretPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                var plain = Encoding.ASCII.GetBytes(next.DeviceToken);
                try
                {
                    file.Write(ProtectedData.Protect(plain, Entropy(next.Address, id), DataProtectionScope.CurrentUser));
                    file.Flush(true);
                }
                finally { CryptographicOperations.ZeroMemory(plain); }
            }
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                staged = true;
                JsonSerializer.Serialize(file, manifest, Json);
                file.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, paths.HostConnectionPath, overwrite: true);
        }
        catch
        {
            if (created) TryDelete(secretPath);
            if (staged) TryDelete(temporary);
            throw;
        }
        if (previous != null) TryDelete(TokenPath(previous.Revision));
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
