using Microsoft.Extensions.Options;
using OpenCodeGoAdapter.Configuration;

namespace OpenCodeGoAdapter.Proxy;

internal sealed class ProviderChecks(IUpstreamTransport direct, IOptions<OpenCodeAdapterOptions> options,
    IServiceProvider services) : IProviderChecks
{
    public ProviderRead? Capture(RouteMode mode, HostOperation operation)
    {
        // Do not resolve validated options during the first-run wizard.
        var target = operation switch
        {
            HostOperation.Models => UpstreamTarget.Build(operation, new Uri(options.Value.UpstreamBaseUrl)),
            HostOperation.GoUsage => UpstreamTarget.Build(operation),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
        var transport = UpstreamRouting.Select(mode, operation, target, direct, services);
        if (transport == null) return null;
        var request = new UpstreamRequest { RouteMode = mode, Operation = operation, Target = target };
        return async (key, token) =>
        {
            var result = await transport.SendOnceAsync(request, key, token).ConfigureAwait(false);
            if (result.Source == ResponseSource.Provider) return result.Response;
            using var failure = result.Response;
            var status = result.Source == ResponseSource.Host ? (int)failure.StatusCode : 0;
            // Never pass a gateway body or interpret a device rejection as a provider-key rejection.
            return new HttpResponseMessage((System.Net.HttpStatusCode)UpstreamRouting.HostError(status).Code);
        };
    }
}

internal static class UpstreamRouting
{
    // Direct does not open the Host store. Missing or unsuitable Host routes never fall back.
    internal static IUpstreamTransport? Select(RouteMode mode, HostOperation operation, Uri target,
        IUpstreamTransport direct, IServiceProvider? services, HttpResponse? response = null) => mode switch
    {
        RouteMode.Direct => direct,
        RouteMode.AdapterHost when HostProtocol.MatchesTarget(operation, HostProtocol.Route(operation).Method,
            target.OriginalString, target) => response == null
                ? services?.GetService<HostConnectionService>()?.CaptureTransport()
                : services?.GetService<HostConnectionService>()?.CaptureTransport(response),
        _ => null
    };

    internal static (int Code, string Message, string Type) HostError(int status) => status switch
    {
        400 => (502, "AdapterHost rejected the request.", "host_protocol_error"),
        401 => (502, "AdapterHost device authentication failed.", "host_authentication_error"),
        403 => (502, "AdapterHost denied this destination.", "host_permission_error"),
        429 => (429, "AdapterHost is busy.", "host_rate_limit"),
        504 => (504, "AdapterHost request timed out.", "timeout_error"),
        _ => (502, "AdapterHost request failed.", "host_error")
    };
}
