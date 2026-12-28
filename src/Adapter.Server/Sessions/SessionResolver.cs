using Microsoft.Extensions.Options;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Logging;

namespace OpenCodeGoAdapter.Sessions;

/// <summary>Adapts ASP.NET request lifetime, headers and buffering to the core resolver.</summary>
public sealed class SessionResolver(AdapterLogger logger, IOptions<OpenCodeAdapterOptions> options)
{
    private readonly SessionIdentity _identity = new(logger, options.Value);

    public async ValueTask<SessionResolutionResult> ResolveAsync(
        HttpContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted, cancellationToken);
        linked.Token.ThrowIfCancellationRequested();
        var request = context.Request;
        request.EnableBuffering();
        string? Header(string name)
        {
            var value = request.Headers[name].ToString();
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }

        return await _identity.ResolveAsync(request.Body, context.Features.Get<AdapterProfile>()?.Settings,
            Header("x-opencode-session-id") ?? Header("x-opencode-session") ??
            Header("x-session-id") ?? Header("session-id"),
            Header("x-interaction-id"), Header("x-initiator"), linked.Token);
    }
}
