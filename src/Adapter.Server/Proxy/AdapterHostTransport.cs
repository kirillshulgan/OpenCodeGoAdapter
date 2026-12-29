using System.Net;
using System.Net.Http.Headers;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Credentials;

namespace OpenCodeGoAdapter.Proxy;

/// <summary>One Host generation for the entire logical request. No probes, retries or direct fallback.</summary>
public sealed class AdapterHostTransport : IUpstreamTransport
{
    private readonly IHttpClientFactory _clients;
    private readonly HostConnection _connection;
    private readonly Action<HostConnection, HostCheckStatus>? _observe;
    public Guid ConnectionRevision => _connection.Revision;

    internal AdapterHostTransport(IHttpClientFactory clients, HostConnection connection,
        Action<HostConnection, HostCheckStatus>? observe = null)
    {
        _clients = clients;
        _connection = connection;
        _observe = observe;
    }

    public async Task<AttemptResponse> SendOnceAsync(UpstreamRequest request, string providerKey,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (request.RouteMode != RouteMode.AdapterHost)
            throw new InvalidOperationException("AdapterHost requires an explicit Host route.");

        var route = HostProtocol.Route(request.Operation);
        var chat = request.Operation == HostOperation.Chat;
        if (!CredentialService.IsValid(providerKey) ||
            !HostProtocol.MatchesTarget(request.Operation, route.Method, request.Target.OriginalString, request.Target) ||
            !HostProtocol.HasRequiredFields(HostRequestKind.Forward, request.Target.AbsoluteUri, providerKey) ||
            (chat ? request.Body is not { CanRead: true, CanSeek: true } || request.ContentLength is <= 0
                  : request.Body != null || request.ContentLength != null) ||
            (request.SessionId != null && !HostProtocol.IsAllowedSession(request.SessionId, chat)))
            throw new InvalidOperationException("Invalid AdapterHost request.");

        using var message = new HttpRequestMessage(route.Method, route.Path)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        _connection.Authorize(message);
        if (message.Headers.Authorization!.Parameter == providerKey)
            throw new InvalidOperationException("Provider and device credentials must differ.");
        message.Headers.Add(HostProtocol.TargetHeader, request.Target.AbsoluteUri);
        message.Headers.Add(HostProtocol.KeyHeader, providerKey);
        if (request.SessionId != null) message.Headers.Add("x-opencode-session", request.SessionId);
        foreach (var field in request.Accept)
        {
            foreach (var item in (field ?? "").Split(','))
            {
                var media = item.Trim().ToLowerInvariant();
                if (HostProtocol.IsAllowedAccept(media, chat))
                    message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(media));
            }
        }
        if (request.Body != null)
            message.Content = new ReplayContent(request.Body, request.ContentLength, token);

        using var client = _clients.CreateClient(HostConnectionService.HttpClientName);
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is HttpRequestException or IOException or OperationCanceledException)
        {
            _observe?.Invoke(_connection, ex is OperationCanceledException
                ? HostCheckStatus.Timeout : HostCheckStatus.Unreachable);
            throw;
        }
        try
        {
            token.ThrowIfCancellationRequested();
            // Do not retain the outbound credentials through the caller-owned response.
            response.RequestMessage = null;
            var source = response.Headers.TryGetValues(HostProtocol.SourceHeader, out var values)
                ? HostProtocol.ReadSource(values.ToArray()) : ResponseSource.Unknown;
            var status = (int)response.StatusCode;
            if (source == ResponseSource.Unknown || status is < 200 or >= 600 or (>= 300 and < 400) ||
                (source == ResponseSource.Host && status < 400) || response.Content.Headers.Contains("Content-Encoding"))
            {
                _observe?.Invoke(_connection, HostCheckStatus.InvalidResponse);
                throw new HttpRequestException("Invalid AdapterHost response.");
            }

            // A provider 401 or 429 is still a valid response through Host, not a device failure.
            _observe?.Invoke(_connection, (source, status) switch
            {
                (ResponseSource.Host, 401) => HostCheckStatus.Unauthorized,
                (ResponseSource.Host, 403) => HostCheckStatus.Forbidden,
                (ResponseSource.Host, _) => HostCheckStatus.HostError,
                _ => HostCheckStatus.Success
            });

            foreach (var header in response.Headers.Select(h => h.Key).Where(HostProtocol.IsReserved).ToArray())
                response.Headers.Remove(header);
            return new(response, source);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }
}
