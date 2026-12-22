using OpenCodeGoAdapter.Logging;
using OpenCodeGoAdapter.Sessions;

namespace OpenCodeGoAdapter.Proxy;

/// <summary>
/// Registers local health and OpenAI-compatible proxy endpoints.
/// </summary>
public static class ProxyEndpoints
{
    public static IEndpointRouteBuilder MapProxyEndpoints(
        this IEndpointRouteBuilder endpoints,
        string applicationVersion)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapGet(
            "/health",
            async (HttpContext context, AdapterLogger logger) =>
            {
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                await Results.Ok(new { status = "ok", version = applicationVersion })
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
