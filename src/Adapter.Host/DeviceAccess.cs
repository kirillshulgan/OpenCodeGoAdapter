using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Primitives;
using OpenCodeGoAdapter.Proxy;

namespace OpenCodeGoAdapter.Host;

// Snapshot for one listener lifetime. No raw device tokens or provider keys in configuration.
internal sealed class DeviceAccess
{
    private readonly List<(byte[] Digest, Grants Grants)> _devices = [];

    internal sealed class Grants
    {
        private readonly HashSet<(HostOperation, string)> _allowed = [];

        public Grants(DestinationSettings[] permissions)
        {
            foreach (var rule in permissions ?? throw new InvalidDataException())
            {
                var operation = rule?.Operation switch
                {
                    "models" => HostOperation.Models,
                    "chat" => HostOperation.Chat,
                    "usage" => HostOperation.GoUsage,
                    _ => throw new InvalidDataException()
                };
                if (!HostProtocol.TryParseTarget(rule.TargetUrl, out var target) ||
                    !HostProtocol.MatchesTarget(operation, HostProtocol.Route(operation).Method,
                        rule.TargetUrl, target) ||
                    !_allowed.Add((operation, target.AbsoluteUri)))
                    throw new InvalidDataException();
            }
        }

        public bool Allows(HostOperation operation, Uri target) =>
            _allowed.Contains((operation, target.AbsoluteUri));
    }

    public DeviceAccess(DeviceSettings[] devices)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var device in devices ?? throw new InvalidDataException())
        {
            if (device?.TokenSha256 is not { Length: 64 } hex ||
                !hex.All(char.IsAsciiHexDigit) || !seen.Add(hex))
                throw new InvalidDataException();
            _devices.Add((Convert.FromHexString(hex), new Grants(device.Permissions)));
        }
    }

    public Grants? Authenticate(StringValues authorization)
    {
        const string prefix = "Bearer ";
        if (authorization.Count != 1 || authorization[0] is not { } value ||
            value.Length != prefix.Length + 64 || !value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return null;

        var token = value.AsSpan(prefix.Length);
        if (token.ContainsAnyExcept("0123456789abcdefABCDEF")) return null;
        Span<byte> bytes = stackalloc byte[64];
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        Encoding.ASCII.GetBytes(token, bytes);
        SHA256.HashData(bytes, digest);
        CryptographicOperations.ZeroMemory(bytes);

        Grants? match = null;
        foreach (var device in _devices)
            if (CryptographicOperations.FixedTimeEquals(device.Digest, digest))
                match = device.Grants;
        return match;
    }
}
