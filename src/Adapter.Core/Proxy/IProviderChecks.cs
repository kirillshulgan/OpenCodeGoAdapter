using OpenCodeGoAdapter.Configuration;

namespace OpenCodeGoAdapter.Proxy;

/// <summary>One GET per key. The caller owns the response and bounds any body reads.</summary>
public delegate Task<HttpResponseMessage> ProviderRead(string providerKey, CancellationToken token);

public interface IProviderChecks
{
    // Resolve once per action, including a refresh of multiple slots. Null means no usable route.
    ProviderRead? Capture(RouteMode mode, HostOperation operation);
}
