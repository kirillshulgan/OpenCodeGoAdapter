namespace OpenCodeGoAdapter.Proxy;

public enum HostOperation { Models, Chat, GoUsage }

/// <summary>Build the provider URI independently of the local listener and the selected transport.</summary>
public static class UpstreamTarget
{
    public const string GoUsageUrl = "https://opencode.ai/inference/go/v1/usage";
    private static readonly Uri GoUsage = new(GoUsageUrl);

    // Only these operations have a path relative to a configured API base.
    public static string RelativePath(HostOperation operation) => operation switch
    {
        HostOperation.Models => "models",
        HostOperation.Chat => "chat/completions",
        _ => throw new ArgumentOutOfRangeException(nameof(operation))
    };

    public static Uri Build(HostOperation operation, Uri? providerBase = null)
    {
        if (operation == HostOperation.GoUsage) return GoUsage;
        var relativePath = RelativePath(operation);

        // Configuration requires HTTPS. Direct tests also use a loopback HTTP origin.
        // Never silently replace the last path segment of a provider prefix.
        if (providerBase is not { IsAbsoluteUri: true } ||
            !(providerBase.Scheme == Uri.UriSchemeHttps ||
              (providerBase.Scheme == Uri.UriSchemeHttp && providerBase.IsLoopback)) ||
            providerBase.UserInfo.Length != 0 || providerBase.Query.Length != 0 ||
            providerBase.Fragment.Length != 0 || !providerBase.AbsolutePath.EndsWith('/'))
            throw new InvalidOperationException("Invalid provider base URL.");

        return new Uri(providerBase, relativePath);
    }
}
