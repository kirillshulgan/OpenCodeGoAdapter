using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Logging;

namespace OpenCodeGoAdapter.Proxy;

/// <summary>
/// Validates the local adapter API key for /v1 endpoints.
/// </summary>
public sealed class AuthenticationMiddleware
{
    private readonly RequestDelegate _next;
    private readonly AdapterLogger _logger;
    private readonly OpenCodeAdapterOptions _options;

    public AuthenticationMiddleware(
        RequestDelegate next,
        AdapterLogger logger,
        IOptions<OpenCodeAdapterOptions> options)
    {
        _next = next;
        _logger = logger;

        _options = options.Value;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        // Health checks and other local endpoints remain public.
        if (!context.Request.Path.StartsWithSegments("/v1"))
        {
            await _next(context);

            return;
        }

        var authorization =
            context.Request.Headers.Authorization.ToString();

        var actualAuthorization =
            Encoding.UTF8.GetBytes(authorization);

        var profile = context.Features.Get<AdapterProfile>();
        if (profile is null && _options.Profiles.Length > 0)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var localKey = profile?.LocalKey ?? _options.AdapterKey;
        var isAuthorized = localKey.Length > 0 && CryptographicOperations.FixedTimeEquals(
            actualAuthorization, Encoding.UTF8.GetBytes($"Bearer {localKey}"));

        if (!isAuthorized)
        {
            _logger.Warning("Authentication.Failed");

            context.Response.StatusCode =
                StatusCodes.Status401Unauthorized;

            await context.Response.WriteAsJsonAsync(
                new
                {
                    error = new
                    {
                        message = "Invalid local adapter API key.",
                        type = "authentication_error"
                    }
                },
                cancellationToken: context.RequestAborted);

            return;
        }

        // Only the local transport may originate Host control fields. Reject even empty or unknown
        // fields before session resolution, key selection or any network operation.
        if (context.Request.Headers.Keys.Any(HostProtocol.IsReserved))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(
                new { error = new { message = "Reserved adapter header.", type = "invalid_request_error" } },
                cancellationToken: context.RequestAborted);
            return;
        }

        await _next(context);
    }
}
