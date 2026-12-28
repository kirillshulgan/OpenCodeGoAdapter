using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Logging;
using OpenCodeGoAdapter.Sessions;

namespace OpenCodeGoAdapter.Proxy;

/// <summary>
/// Registers local health and OpenAI-compatible proxy endpoints.
/// </summary>
public static class ProxyEndpoints
{
    public static void UseProfileRoutes(this WebApplication app)
    {
        var options = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<OpenCodeAdapterOptions>>().Value;
        if (options.Profiles.Length == 0) return;

        app.Use(async (context, next) =>
        {
            var path = context.Request.Path;
            if (path.Equals("/health"))
            {
                await next(context);
                return;
            }

            foreach (var profile in options.Profiles)
            {
                if (!profile.Settings.Enabled ||
                    !profile.Matches(context.Connection.LocalIpAddress, context.Connection.LocalPort) ||
                    !path.StartsWithSegments(profile.Path, out var remaining) ||
                    remaining.Value?.TrimEnd('/').ToLowerInvariant() is not
                        ("/chat/completions" or "/models" or "/keys/usage"))
                    continue;

                context.Features.Set(profile);
                context.Request.Path = "/v1" + remaining.Value;
                await next(context);
                return;
            }

            context.Response.StatusCode = StatusCodes.Status404NotFound;
        });
    }

    public static IEndpointRouteBuilder MapProxyEndpoints(
        this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapGet(
            "/health",
            async (HttpContext context, AdapterLogger logger) =>
            {
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                await Results.Ok(new { status = "ok", version = AdapterVersion.Value })
                    .ExecuteAsync(context);

                logger.Request(new RequestLogData
                {
                    Method = context.Request.Method,
                    Endpoint = "/health",
                    StatusCode = context.Response.StatusCode,
                    DurationSeconds = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds
                });
            });

        endpoints.MapGet(
            "/v1/models",
            async (
                HttpContext context,
                OpenCodeProxyService proxy) =>
            {
                await proxy.ForwardAsync(
                    context,
                    HttpMethod.Get,
                    "models",
                    null);
            });

        endpoints.MapGet("/v1/keys/usage", (HttpContext context) =>
        {
            var profile = context.Features.Get<AdapterProfile>();
            if (profile is null) return Results.NotFound();
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(profile.Keys.Select((key, index) =>
                new { slot = index + 1, usage = key.Usage() }));
        });

        endpoints.MapPost(
            "/v1/chat/completions",
            async (
                HttpContext context,
                SessionResolver sessionResolver,
                IHostApplicationLifetime lifetime,
                OpenCodeProxyService proxy,
                AdapterLogger logger) =>
            {
                SessionResolutionResult session;

                try
                {
                    session = await sessionResolver.ResolveAsync(
                        context, lifetime.ApplicationStopping);
                }
                catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    return;
                }
                catch (OperationCanceledException)
                    when (context.RequestAborted.IsCancellationRequested)
                {
                    logger.Debug("Request.Cancelled");
                    return;
                }
                catch (IOException)
                    when (context.RequestAborted.IsCancellationRequested)
                {
                    logger.Debug("Request.Cancelled");
                    return;
                }

                await proxy.ForwardAsync(
                    context,
                    HttpMethod.Post,
                    "chat/completions",
                    session);
            });

        return endpoints;
    }
}
