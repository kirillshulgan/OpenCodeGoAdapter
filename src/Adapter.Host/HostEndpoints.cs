using System.Net;
using Microsoft.AspNetCore.Http.Features;
using OpenCodeGoAdapter.Proxy;

namespace OpenCodeGoAdapter.Host;

internal sealed class HostEndpoints(DeviceAccess access, HostEndpoints.ForwardOnce forward)
{
    internal delegate Task ForwardOnce(HttpResponse response, HttpRequestMessage message, CancellationToken token);

    private const string HealthPath = "/internal/health";
    internal const long MaxBodyBytes = 30_000_000;
    private static readonly HostOperation[] Operations = Enum.GetValues<HostOperation>();

    public async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        response.Headers.CacheControl = "no-store";
        response.Headers[HostProtocol.SourceHeader] = "host";
        var path = request.Path.Value;
        var health = path == HealthPath;
        var kind = HostRequestKind.Status;
        var method = HostProtocol.StatusMethod;
        HostOperation? operation = null;
        if (!health && path != HostProtocol.StatusPath)
        {
            foreach (var candidate in Operations)
            {
                var route = HostProtocol.Route(candidate);
                if (path != route.Path && path != route.CheckPath) continue;
                operation = candidate;
                kind = path == route.Path ? HostRequestKind.Forward : HostRequestKind.Check;
                method = kind == HostRequestKind.Forward ? route.Method : HostProtocol.CheckMethod;
                break;
            }
            if (operation is null)
            {
                response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
        }

        var headers = request.Headers;
        DeviceAccess.Grants? grants = null;
        if (health)
        {
            if (context.Connection.RemoteIpAddress is not { } peer || !IPAddress.IsLoopback(peer))
            {
                response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
        }
        else if ((grants = access.Authenticate(headers.Authorization)) is null)
        {
            response.Headers.WWWAuthenticate = "Bearer";
            response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        if (request.Method != method.Method)
        {
            response.Headers.Allow = method.Method;
            response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }
        var targets = headers[HostProtocol.TargetHeader];
        var keys = headers[HostProtocol.KeyHeader];
        var chat = kind == HostRequestKind.Forward && operation == HostOperation.Chat;
        var hasBody = context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true;
        if (context.Features.Get<IHttpRequestFeature>()?.RawTarget != path ||
            hasBody != chat || (health && headers.ContainsKey("Authorization")) ||
            headers.Keys.Any(IsUnknownControl) || !HostProtocol.HasRequiredFields(kind, targets, keys))
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (health)
        {
            response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }
        if (kind == HostRequestKind.Status)
        {
            await response.WriteAsJsonAsync(new { version = AdapterVersion.Value, protocolVersion = HostProtocol.Version },
                context.RequestAborted);
            return;
        }
        if (!HostProtocol.TryParseTarget(targets, out var target))
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (!grants!.Allows(operation!.Value, target))
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (kind == HostRequestKind.Check)
        {
            response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        if (request.ContentLength > MaxBodyBytes)
        {
            response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }
        using var message = ProviderRequest.Create(request, method, target, keys[0]!);
        if (message is null)
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        await forward(response, message, context.RequestAborted);
    }

    private static bool IsUnknownControl(string name) =>
        HostProtocol.IsReserved(name) &&
        !name.Equals(HostProtocol.TargetHeader, StringComparison.OrdinalIgnoreCase) &&
        !name.Equals(HostProtocol.KeyHeader, StringComparison.OrdinalIgnoreCase);
}
