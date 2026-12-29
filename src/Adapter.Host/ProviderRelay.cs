using System.Net;
using Microsoft.AspNetCore.Http.Features;
using OpenCodeGoAdapter.Proxy;

namespace OpenCodeGoAdapter.Host;

internal sealed class ProviderRelay : IDisposable
{
    private readonly HttpClient _client;
    private readonly SemaphoreSlim _slots;
    private readonly TimeSpan _timeout;
    private readonly CancellationToken _stopping;

    public ProviderRelay(HostSettings settings, HttpMessageHandler handler, CancellationToken stopping)
    {
        _client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd(AdapterVersion.UserAgent);
        _slots = new SemaphoreSlim(settings.MaxConcurrentRequests, settings.MaxConcurrentRequests);
        _timeout = TimeSpan.FromSeconds(settings.RequestTimeoutSeconds);
        _stopping = stopping;
    }

    public async Task ForwardAsync(HttpResponse response, HttpRequestMessage request, CancellationToken aborted)
    {
        if (!_slots.Wait(0))
        {
            response.StatusCode = StatusCodes.Status429TooManyRequests;
            return;
        }
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(aborted, _stopping);
            deadline.CancelAfter(_timeout);
            var token = deadline.Token;
            request.Version = HttpVersion.Version11;
            request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
            using var upstream = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            var status = (int)upstream.StatusCode;
            if (status is < 200 or >= 600 or (>= 300 and < 400) ||
                upstream.Content.Headers.ContentEncoding.Count != 0)
            {
                Fail(response, StatusCodes.Status502BadGateway);
                return;
            }

            response.StatusCode = status;
            response.Headers[HostProtocol.SourceHeader] = "provider";
            foreach (var header in upstream.Headers.Concat(upstream.Content.Headers))
            {
                if (HostProtocol.CanCopyResponseHeader(header.Key))
                    response.Headers[header.Key] = header.Value.ToArray();
            }
            if (status is 204 or 205) return;
            response.ContentLength = upstream.Content.Headers.ContentLength;
            await RelayBodyAsync(response, upstream.Content, token);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException
            or System.Net.Sockets.SocketException)
        {
            if (aborted.IsCancellationRequested || _stopping.IsCancellationRequested)
                response.HttpContext.Abort();
            else if (error is BadHttpRequestException badRequest)
                Fail(response, badRequest.StatusCode);
            else
                Fail(response, error is OperationCanceledException
                    ? StatusCodes.Status504GatewayTimeout : StatusCodes.Status502BadGateway);
        }
        finally
        {
            _slots.Release();
        }
    }

    private static async Task RelayBodyAsync(HttpResponse response, HttpContent content, CancellationToken token)
    {
        response.HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        await using var input = await content.ReadAsStreamAsync(token);
        var output = response.BodyWriter;
        while (true)
        {
            var count = await input.ReadAsync(output.GetMemory(8192)[..8192], token);
            if (count == 0) return;
            output.Advance(count);
            var result = await output.FlushAsync(token);
            if (result.IsCanceled || result.IsCompleted) return;
        }
    }

    private static void Fail(HttpResponse response, int code)
    {
        if (response.HasStarted)
        {
            response.HttpContext.Abort();
            return;
        }
        response.Clear();
        response.Headers.CacheControl = "no-store";
        response.Headers[HostProtocol.SourceHeader] = "host";
        response.StatusCode = code;
    }

    public void Dispose()
    {
        _client.Dispose();
        _slots.Dispose();
    }
}
