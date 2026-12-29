using System.Net.Http.Headers;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Credentials;

namespace OpenCodeGoAdapter.Proxy;

public sealed class DirectTransport(IHttpClientFactory clients) : IUpstreamTransport
{
    public const string HttpClientName = "OpenCodeGo";

    public async Task<AttemptResponse> SendOnceAsync(
        UpstreamRequest request, string providerKey, CancellationToken token)
    {
        if (request.RouteMode != RouteMode.Direct)
            throw new InvalidOperationException("Direct transport requires an explicit direct route.");
        if (!CredentialService.IsValid(providerKey))
            throw new InvalidOperationException("A valid provider key is required.");
        using var client = clients.CreateClient(HttpClientName);
        using var message = new HttpRequestMessage(HostProtocol.Route(request.Operation).Method, request.Target);
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", providerKey);
        if (request.SessionId is not null)
            message.Headers.Add("x-opencode-session", request.SessionId);
        foreach (var accept in request.Accept)
            if (!string.IsNullOrWhiteSpace(accept))
                message.Headers.TryAddWithoutValidation("Accept", accept);

        if (request.Body is not null)
            message.Content = new ReplayContent(request.Body, request.ContentLength, token);

        var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);
        // Direct responses always originate from the provider, regardless of any X-Adapter-* headers.
        return new(response, ResponseSource.Provider);
    }
}
