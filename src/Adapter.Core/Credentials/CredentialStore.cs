using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenCodeGoAdapter.Configuration;

namespace OpenCodeGoAdapter.Credentials;

public enum CredentialProtection { WindowsDpapi, PlainText }

public sealed record CredentialSettings
{
    public required int SchemaVersion { get; init; }
    public required CredentialProtection Protection { get; init; }
    public string? AdapterKey { get; init; }
    public string? UpstreamApiKey { get; init; }

    public override string ToString() => $"Credentials v{SchemaVersion} ({Protection})";
}

public sealed class CredentialStore(ApplicationPaths paths)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter<CredentialProtection>(allowIntegerValues: false) }
    };

    public string Location => paths.CredentialsPath;

    public CredentialSettings? Load()
    {
        try
        {
            using var stream = File.OpenRead(Location);
            if (stream.Length > 65536)
                throw new InvalidDataException();
            var data = JsonSerializer.Deserialize<CredentialSettings>(stream, Json);
            if (data is not { SchemaVersion: 1 } || !Enum.IsDefined(data.Protection))
                throw new InvalidDataException();
            return data with
            {
                AdapterKey = Transform(data.AdapterKey, data.Protection, false),
                UpstreamApiKey = Transform(data.UpstreamApiKey, data.Protection, false)
            };
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public void Save(CredentialSettings data)
    {
        if (data.SchemaVersion != 1 || !Enum.IsDefined(data.Protection))
            throw new InvalidDataException();
        var stored = data with
        {
            AdapterKey = Transform(data.AdapterKey, data.Protection, true),
            UpstreamApiKey = Transform(data.UpstreamApiKey, data.Protection, true)
        };
        Directory.CreateDirectory(paths.DirectoryPath);
        var temporary = $"{Location}.{Guid.NewGuid():N}.tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporary, options))
            {
                JsonSerializer.Serialize(stream, stored, Json);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, Location, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public void Delete() => File.Delete(Location);

    private static string? Transform(string? value, CredentialProtection protection, bool encrypt)
    {
        if (value is null || protection == CredentialProtection.PlainText)
            return value;
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();

        var bytes = encrypt ? Encoding.UTF8.GetBytes(value) : Convert.FromBase64String(value);
        try
        {
            if (encrypt)
                return Convert.ToBase64String(ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));

            var plain = ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser);
            try { return Encoding.UTF8.GetString(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }
}
