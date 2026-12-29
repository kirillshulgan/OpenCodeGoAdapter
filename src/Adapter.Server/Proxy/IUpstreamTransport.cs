using Microsoft.Extensions.Primitives;
using OpenCodeGoAdapter.Configuration;

namespace OpenCodeGoAdapter.Proxy;

/// <summary>One send, no key selection or retries. The caller owns the response and the input stream.</summary>
public interface IUpstreamTransport
{
    Task<AttemptResponse> SendOnceAsync(UpstreamRequest request, string providerKey, CancellationToken token);
}

// Only the selected provider key crosses the transport boundary, separately from the reusable request.
public sealed class UpstreamRequest
{
    public required RouteMode RouteMode { get; init; }
    public required HostOperation Operation { get; init; }
    public required Uri Target { get; init; }
    public string? SessionId { get; init; }
    public StringValues Accept { get; init; }
    public Stream? Body { get; init; }
    public long? ContentLength { get; init; }
}

public readonly record struct AttemptResponse(HttpResponseMessage Response, ResponseSource Source);
