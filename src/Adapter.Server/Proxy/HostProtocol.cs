using Microsoft.Extensions.Primitives;

namespace OpenCodeGoAdapter.Proxy;

public enum HostRequestKind { Status, Check, Forward }
public enum ResponseSource { Unknown, Host, Provider }

/// <summary>Wire rules only. No listener, network access, credential storage or profile changes.</summary>
public static class HostProtocol
{
    public const int Version = 1;
    public const string TargetHeader = "X-Adapter-Target-Url";
    public const string KeyHeader = "X-Adapter-Provider-Key";
    public const string SourceHeader = "X-Adapter-Response-Source";
    public const string StatusPath = "/host/v1/status";
    public const string GoUsageUrl = UpstreamTarget.GoUsageUrl;
    public static HttpMethod StatusMethod => HttpMethod.Get;
    public static HttpMethod CheckMethod => HttpMethod.Post;

    // These requests can be prepared before adapter setup. Device authentication belongs
    // to the Host client, never to the provider client or its credential store.
    public static HttpRequestMessage CreateStatusRequest() => new(StatusMethod, StatusPath);

    public static HttpRequestMessage CreateCheckRequest(HostOperation operation, Uri target)
    {
        var route = Route(operation);
        if (!MatchesTarget(operation, route.Method, target.OriginalString, target))
            throw new ArgumentException("Invalid check target.", nameof(target));
        var request = new HttpRequestMessage(CheckMethod, route.CheckPath);
        request.Headers.Add(TargetHeader, target.AbsoluteUri);
        return request;
    }

    public static (HttpMethod Method, string Path, string CheckPath) Route(HostOperation operation) =>
        operation switch
        {
            HostOperation.Models => (HttpMethod.Get, "/host/v1/models", "/host/v1/check/models"),
            HostOperation.Chat => (HttpMethod.Post, "/host/v1/chat/completions", "/host/v1/check/chat"),
            HostOperation.GoUsage => (HttpMethod.Get, "/host/v1/usage", "/host/v1/check/usage"),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };

    public static bool IsReserved(string header) =>
        header.StartsWith("X-Adapter-", StringComparison.OrdinalIgnoreCase);

    // Only the two request control fields. Validate the device separately and call MatchesTarget
    // for both Check and Forward, using the method of the destination operation.
    public static bool HasRequiredFields(HostRequestKind kind, StringValues targets, StringValues keys)
    {
        static bool Single(StringValues values) =>
            values.Count == 1 && values[0] is { Length: > 0 } value &&
            value.All(c => c is >= '!' and <= '~' and not ',');

        return kind switch
        {
            HostRequestKind.Status => targets.Count == 0 && keys.Count == 0,
            HostRequestKind.Check => Single(targets) && keys.Count == 0,
            HostRequestKind.Forward => Single(targets) && Single(keys) && keys[0]!.Length <= 4096,
            _ => false
        };
    }

    public static ResponseSource ReadSource(StringValues values) =>
        values.Count == 1 ? values[0] switch
        {
            "provider" => ResponseSource.Provider,
            "host" => ResponseSource.Host,
            _ => ResponseSource.Unknown
        } : ResponseSource.Unknown;

    // Authorization is always created for the next hop, never copied from an incoming request.
    public static bool CanCopyRequestHeader(string name) =>
        name.ToLowerInvariant() is "accept" or "content-type" or "x-opencode-session";

    public static bool IsAllowedAccept(string media, bool chat) =>
        media is "application/json" or "*/*" || (chat && media == "text/event-stream");

    public static bool IsAllowedSession(string? session, bool chat) =>
        chat && session?.Length == 36 && Guid.TryParseExact(session, "D", out _);

    public static bool CanCopyResponseHeader(string name) =>
        name.ToLowerInvariant() is "content-type" or "retry-after"
            or "x-ratelimit-remaining-requests" or "x-ratelimit-limit-requests" or "x-ratelimit-reset-requests"
            or "x-ratelimit-remaining-tokens" or "x-ratelimit-limit-tokens" or "x-ratelimit-reset-tokens";

    // Validate the original spelling before using a parsed URI. This is NOT a DNS or TLS check.
    public static bool TryParseTarget(StringValues values,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? target)
    {
        target = null;
        if (values.Count != 1 || values[0] is not { Length: > 0 } value ||
            value.Any(c => c is < '!' or > '~' or ',' or '%' or '\\' or '?' or '#' or '@') ||
            !Uri.TryCreate(value, UriKind.Absolute, out var parsed) ||
            parsed.Scheme != Uri.UriSchemeHttps || parsed.Port < 1 ||
            parsed.HostNameType != UriHostNameType.Dns || parsed.IsLoopback ||
            parsed.Host.Contains('*') || parsed.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
            return false;

        // Ban silent normalization of the path. Only the default HTTPS port may be omitted.
        var prefix = parsed.GetLeftPart(UriPartial.Authority);
        if (!value.EndsWith(parsed.AbsolutePath, StringComparison.Ordinal)) return false;
        var authority = value[..^parsed.AbsolutePath.Length];
        if (!authority.Equals(prefix, StringComparison.OrdinalIgnoreCase) &&
            !(parsed.IsDefaultPort && authority.Equals(prefix + ":443", StringComparison.OrdinalIgnoreCase)))
            return false;
        target = parsed;
        return true;
    }

    // Compare the wire value with one trusted operation-specific permission, not an arbitrary base URL.
    public static bool MatchesTarget(HostOperation operation, HttpMethod method, StringValues values,
        Uri allowedTarget)
    {
        if (!allowedTarget.IsAbsoluteUri || method != Route(operation).Method ||
            !TryParseTarget(values, out var target) ||
            !target.AbsoluteUri.Equals(allowedTarget.AbsoluteUri, StringComparison.Ordinal))
            return false;

        return operation switch
        {
            HostOperation.Models or HostOperation.Chat =>
                target.AbsolutePath.EndsWith("/" + UpstreamTarget.RelativePath(operation), StringComparison.Ordinal),
            HostOperation.GoUsage => target.AbsoluteUri == GoUsageUrl,
            _ => false
        };
    }
}
