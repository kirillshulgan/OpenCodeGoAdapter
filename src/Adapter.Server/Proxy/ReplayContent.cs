using System.Net;
using System.Net.Http.Headers;

namespace OpenCodeGoAdapter.Proxy;

// SessionResolver enables buffering. Each attempt borrows the body without taking ownership.
internal sealed class ReplayContent : HttpContent
{
    private readonly Stream _body;
    private readonly long? _length;
    private readonly CancellationToken _requestToken;

    public ReplayContent(Stream body, long? length, CancellationToken requestToken)
    {
        _body = body;
        _length = length;
        _requestToken = requestToken;
        Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        Headers.ContentLength = length;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, _requestToken);

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
    {
        if (!token.CanBeCanceled) token = _requestToken;
        token.ThrowIfCancellationRequested();
        _body.Position = 0;
        return _body.CopyToAsync(stream, token);
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _length ?? 0;
        return _length.HasValue;
    }
}
