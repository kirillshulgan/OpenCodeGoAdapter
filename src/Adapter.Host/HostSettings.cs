using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenCodeGoAdapter.Host;

public sealed class HostSettings
{
    public const string DefaultUrl = "http://127.0.0.1:5160";
    public string ListenUrl { get; init; } = DefaultUrl;
    public int ShutdownTimeoutSeconds { get; init; } = 10;
    public int RequestTimeoutSeconds { get; init; } = 1800;
    public int MaxConcurrentRequests { get; init; } = 32;
    public DeviceSettings[] Devices { get; init; } = [];

    // Only explicitly selected Host configuration is read. No appsettings, user settings,
    // automatic reload or generic ASP.NET Core command line/environment binding.
    public static HostSettings Load(string[] args)
    {
        var path = args switch
        {
            [] => Environment.GetEnvironmentVariable("ADAPTERHOST_CONFIG"),
            ["--config", var file] => file,
            _ => throw new InvalidDataException()
        };
        if (path is null) return new();
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidDataException();
        using var input = File.OpenRead(path);
        if (input.Length > 65536) throw new InvalidDataException();
        var settings = JsonSerializer.Deserialize<HostSettings>(input, new JsonSerializerOptions
        {
            AllowDuplicateProperties = false,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            RespectNullableAnnotations = true
        }) ?? throw new InvalidDataException();
        settings.Validate();
        return settings;
    }

    public IPEndPoint Validate() => Validate(out _);

    internal IPEndPoint Validate(out DeviceAccess access)
    {
        // No wildcard, DNS resolution, alternate IP spelling or silent URI normalization.
        // Non-loopback listeners require a protected ingress in a later stage.
        if (ShutdownTimeoutSeconds is < 1 or > 120 ||
            RequestTimeoutSeconds is < 1 or > 3600 || MaxConcurrentRequests is < 1 or > 1024 ||
            !Uri.TryCreate(ListenUrl, UriKind.Absolute, out var uri) || uri.Port < 1 ||
            !IPAddress.TryParse(uri.DnsSafeHost, out var address) ||
            !(address.Equals(IPAddress.Loopback) || address.Equals(IPAddress.IPv6Loopback)))
            throw new InvalidDataException();
        var endpoint = new IPEndPoint(address, uri.Port);
        if (ListenUrl != $"http://{endpoint}") throw new InvalidDataException();
        access = new DeviceAccess(Devices);
        return endpoint;
    }
}

public sealed class DeviceSettings
{
    public required string TokenSha256 { get; init; }
    public required DestinationSettings[] Permissions { get; init; }
}

public sealed class DestinationSettings
{
    public required string Operation { get; init; }
    public required string TargetUrl { get; init; }
}
