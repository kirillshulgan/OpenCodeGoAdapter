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
            () => Results.Ok(new
            {
                status = "ok",
                version = applicationVersion
            }));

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
                OpenCodeProxyService proxy,
                AdapterLogger logger) =>
            {
                SessionResolutionResult session;

                try
                {
                    session = await sessionResolver.ResolveAsync(
                        context);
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