using System.Net.Http.Headers;

namespace OpenCodeGoAdapter.Credentials;

/// <summary>One immutable connection generation. The token is not part of the public data model.</summary>
public sealed class HostConnection
{
    private const int TokenLength = 64;
    public Uri Address { get; }
    public Guid Revision { get; }
    internal string DeviceToken { get; }

    private HostConnection(Uri address, string token, Guid revision)
    {
        Address = address;
        DeviceToken = token;
        Revision = revision;
    }

    public static HostConnection Create(string address, string token) => Restore(address, token, Guid.NewGuid());

    internal static HostConnection Restore(string address, string token, Guid revision)
    {
        if (revision == Guid.Empty || token is not { Length: TokenLength } || !token.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Invalid device credential.");
        return new HostConnection(ParseAddress(address), token, revision);
    }

    // Match the wire format before truncating metadata, without loading or retaining any device token.
    internal static bool ContainsTokenPattern(string text)
    {
        if (text.Length < TokenLength) return false;
        var digits = 0;
        foreach (var c in text)
        {
            digits = char.IsAsciiHexDigit(c) ? digits + 1 : 0;
            if (digits == TokenLength) return true;
        }
        return false;
    }

    public static Uri ParseAddress(string value)
    {
        if (value is not { Length: > 0 and <= 2048 } || value.Contains('@') ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || uri.Port < 1 ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
            uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidDataException("Invalid Host address.");

        // Do not accept a path that only becomes the root after URI normalization.
        var origin = uri.GetLeftPart(UriPartial.Authority);
        var supplied = value.EndsWith('/') ? value[..^1] : value;
        if (!supplied.Equals(origin, StringComparison.OrdinalIgnoreCase) &&
            !(uri.IsDefaultPort && supplied.Equals(origin + ":443", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Invalid Host address.");
        return new Uri(origin);
    }

    public bool ReusesTokenOnDifferentHost(HostConnection other) =>
        Address != other.Address && DeviceToken == other.DeviceToken;

    // Never let a request URI override the trusted origin or inherit an existing authorization.
    public void Authorize(HttpRequestMessage request)
    {
        if (request.RequestUri is not { IsAbsoluteUri: false } relative ||
            request.Headers.Contains("Authorization") || request.Headers.Contains("Host") ||
            !relative.OriginalString.StartsWith("/host/v1/", StringComparison.Ordinal) ||
            !Uri.TryCreate(Address, relative, out var absolute) ||
            absolute.GetLeftPart(UriPartial.Authority) != Address.GetLeftPart(UriPartial.Authority) ||
            absolute.AbsolutePath != relative.OriginalString || absolute.Query.Length != 0 || absolute.Fragment.Length != 0)
            throw new InvalidOperationException("Invalid Host request.");
        request.RequestUri = absolute;
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DeviceToken);
    }
}
