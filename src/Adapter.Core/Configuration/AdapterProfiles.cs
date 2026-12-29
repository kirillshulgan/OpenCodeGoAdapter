using OpenCodeGoAdapter.Credentials;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace OpenCodeGoAdapter.Configuration;

public enum ClientMode { Auto, Copilot, OpenCode, Off }
public enum KeyMode { Auto, Priority, Pinned }
public enum QuotaSource { Headers, Go }

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ProfileSettings
{
    public required string Url { get; init; }
    public required string UpstreamBaseUrl { get; init; }
    [JsonConverter(typeof(RouteModeConverter))]
    public RouteMode RouteMode { get; init; } = RouteMode.Direct;
    public required string LocalKeyEnv { get; init; }
    public required string[] KeyEnvs { get; init; }
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public ClientMode Compatibility { get; init; }
    public KeyMode Selection { get; init; }
    public string? SelectedKey { get; init; }
    public string[] DisabledKeys { get; init; } = [];
    public Dictionary<string, string> Aliases { get; init; } = [];
    public string Alias(int index) => Aliases.GetValueOrDefault(KeyEnvs[index]) ?? $"#{index + 1}";
    public QuotaSource Quota { get; init; }
    public bool Enabled { get; init; } = true;
    [JsonIgnore] public string Identity => Id.Length > 0 ? Id : Url.TrimEnd('/');
    [JsonIgnore] public string Label => Name.Length > 0 ? Name : Identity;
    public int RequestTimeoutMinutes { get; init; } = 30;
    public int CooldownSeconds { get; init; } = 60;
}

public sealed class AdapterProfile(ProfileSettings settings, string localKey, ProviderKey[] keys)
{
    public ProfileSettings Settings => settings;
    public Uri Address { get; } = new(settings.Url);
    [JsonIgnore] public string LocalKey => localKey;
    public ProviderKey[] Keys => keys;
    public ProviderKey[] Candidates()
    {
        var order = Enumerable.Range(0, Keys.Length)
            .Where(i => !settings.DisabledKeys.Contains(settings.KeyEnvs[i]));
        if (settings.Selection == KeyMode.Pinned)
            order = order.Where(i => settings.KeyEnvs[i] == settings.SelectedKey);
        else if (settings.Selection == KeyMode.Priority)
            order = order.OrderByDescending(i => settings.KeyEnvs[i] == settings.SelectedKey);
        return order.Select(i => Keys[i]).ToArray();
    }

    public string Path => Address.AbsolutePath.TrimEnd('/');

    public bool Matches(IPAddress? localAddress, int localPort) =>
        Address.Port == localPort &&
        (Address.Host == "localhost" ||
         IPAddress.Parse(Address.DnsSafeHost).Equals(localAddress));
}

public static class AdapterProfiles
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record Manifest(int SchemaVersion, JsonElement Profiles);

    internal static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        AllowDuplicateProperties = false,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    public static AdapterProfile[] Load(ApplicationPaths paths)
    {
        var file = Path.Combine(paths.DirectoryPath, "profiles.json");
        string json;
        try { json = File.ReadAllText(file); }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }

        var root = JsonSerializer.Deserialize<JsonElement>(json, Json);
        var legacy = root.ValueKind == JsonValueKind.Array;
        if (!legacy)
        {
            var manifest = root.Deserialize<Manifest>(Json);
            if (manifest is not { SchemaVersion: 2, Profiles.ValueKind: JsonValueKind.Array })
                throw new InvalidDataException("Unsupported profiles.json schema.");
            root = manifest.Profiles;
        }
        var settings = root.Deserialize<ProfileSettings[]>(Json);
        if (settings is not { Length: > 0 })
            throw new InvalidDataException("profiles.json requires at least one profile.");
        // Only an entirely legacy array may omit routes. A mixed array must not leak to Direct.
        if (!legacy || root.EnumerateArray().Any(p => p.ValueKind == JsonValueKind.Object &&
            p.TryGetProperty(nameof(ProfileSettings.RouteMode), out _)))
        {
            for (var i = 0; i < settings.Length; i++)
                if (settings[i] is { } item && !root[i].TryGetProperty(nameof(ProfileSettings.RouteMode), out _))
                    settings[i] = item with { RouteMode = RouteMode.Invalid };
        }
        return Create(settings, new ProfileStore(paths).Lookup);
    }

    public static AdapterProfile[] Create(ProfileSettings[] settings, Func<string, string?> lookup)
    {
        string ReadKey(string name)
        {
            if (string.IsNullOrEmpty(name) || !Regex.IsMatch(name, @"\A[A-Za-z_][A-Za-z0-9_]*\z"))
                throw new InvalidDataException("Invalid environment variable name in profiles.json.");
            var value = lookup(name);
            return CredentialService.IsValid(value) ? value! :
                throw new InvalidDataException($"Missing or invalid profile credential in {name}.");
        }

        var profiles = new List<AdapterProfile>();
        foreach (var item in settings)
        {
            if (item is null || item.Id is null || item.Name is null || !System.Enum.IsDefined(item.RouteMode) ||
                item.Id.Length > 64 || item.Name.Length > 64 || item.Name.Any(char.IsControl) ||
                !Regex.IsMatch(item.Id, @"\A[A-Za-z0-9_-]*\z") ||
                string.IsNullOrEmpty(item.Url) || item.Url.Contains("..") || item.Url.Contains("/./") ||
                item.Url.EndsWith("/.", StringComparison.Ordinal) || item.Url.Contains('%') ||
                item.Url.Contains('\\') || item.Url.Any(char.IsWhiteSpace) ||
                !Uri.TryCreate(item.Url, UriKind.Absolute, out var url) ||
                !OpenCodeAdapterOptions.IsValidListenUrl(url.GetLeftPart(UriPartial.Authority)) ||
                url.Query != "" || url.Fragment != "" ||
                !Regex.IsMatch(url.AbsolutePath, @"\A(/[a-zA-Z0-9_-]+)+/?\z") ||
                url.AbsolutePath.TrimEnd('/').Equals("/health", StringComparison.OrdinalIgnoreCase) ||
                !OpenCodeAdapterOptions.IsValidUpstreamUrl(item.UpstreamBaseUrl) ||
                item.KeyEnvs is not { Length: > 0 } || item.RequestTimeoutMinutes is < 1 or > 180 ||
                item.CooldownSeconds is < 1 or > 86400 ||
                item.Aliases is null || item.Aliases.Keys.Except(item.KeyEnvs).Any() ||
                item.Aliases.Values.Any(a => string.IsNullOrWhiteSpace(a) || a.Length > 48 || a.Any(char.IsControl)) ||
                item.DisabledKeys is null || item.DisabledKeys.Except(item.KeyEnvs).Any() ||
                !item.KeyEnvs.Except(item.DisabledKeys).Any() ||
                (item.Selection != KeyMode.Auto && !item.KeyEnvs.Except(item.DisabledKeys).Contains(item.SelectedKey)) ||
                (item.Quota == QuotaSource.Go && new Uri(item.UpstreamBaseUrl).Authority != "opencode.ai") ||
                profiles.Any(p => p.Settings.Identity.Equals(item.Identity, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException($"Invalid profiles.json entry #{profiles.Count + 1}.");

            var keys = item.KeyEnvs.Select(name => new ProviderKey(ReadKey(name))).ToArray();
            var profile = new AdapterProfile(item, ReadKey(item.LocalKeyEnv), keys);
            foreach (var other in profiles.Where(p => item.Enabled && p.Settings.Enabled && p.Address.Port == url.Port))
            {
                if (other.Address.Host != url.Host &&
                    (other.Address.Host == "localhost" || url.Host == "localhost"))
                    throw new InvalidDataException("Use explicit IPs instead of mixing localhost and IPs on one port.");
                if (other.Address.Host == url.Host &&
                    other.Path.Equals(profile.Path, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Duplicate profile URL.");
            }
            if (keys.Select(k => k.Secret).Distinct().Count() != keys.Length)
                throw new InvalidDataException("Duplicate key in profile pool.");
            profiles.Add(profile);
        }

        if (!profiles.Any(p => p.Settings.Enabled))
            throw new InvalidDataException("Enable at least one profile.");
        var locals = profiles.Select(p => p.LocalKey).ToHashSet();
        if (profiles.SelectMany(p => p.Keys).Any(k => locals.Contains(k.Secret)))
            throw new InvalidDataException("Local and provider keys must be separate.");
        return profiles.ToArray();
    }
}
