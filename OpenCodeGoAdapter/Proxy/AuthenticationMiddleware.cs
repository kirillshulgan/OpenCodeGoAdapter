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
    private readonly byte[] _expectedAuthorization;

    public AuthenticationMiddleware(
        RequestDelegate next,
        AdapterLogger logger,
        IOptions<OpenCodeAdapterOptions> options)
    {
        _next = next;
        _logger = logger;

        var expected =
            $"Bearer {options.Value.AdapterKey}";

        _expectedAuthorization =
            Encoding.UTF8.GetBytes(expected);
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

        var isAuthorized =
            CryptographicOperations.FixedTimeEquals(
                actualAuthorization,
                _expectedAuthorization);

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

        await _next(context);
    }
}