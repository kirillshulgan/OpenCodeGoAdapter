using System.Net.Http.Headers;
using OpenCodeGoAdapter.Proxy;

namespace OpenCodeGoAdapter.Host;

internal static class ProviderRequest
{
    // Never clone request headers. Only emit known values and the credential for this attempt.
    public static HttpRequestMessage? Create(HttpRequest request, HttpMethod method, Uri target, string key)
    {
        var headers = request.Headers;
        var chat = method == HttpMethod.Post;
        var session = headers["x-opencode-session"];
        if (headers.Authorization[0]!.AsSpan("Bearer ".Length).SequenceEqual(key) ||
            headers.ContainsKey("Content-Encoding") ||
            (session.Count != 0 && (session.Count != 1 || !HostProtocol.IsAllowedSession(session[0], chat))))
            return null;
        if (chat && (headers.ContentType.Count != 1 ||
            !MediaTypeHeaderValue.TryParse(request.ContentType, out var type) ||
            !string.Equals(type.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
            type.Parameters.Count > 1 || (type.Parameters.Count == 1 &&
                !string.Equals(type.CharSet?.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase))))
            return null;

        var accept = new List<string>();
        foreach (var field in headers.Accept)
        {
            foreach (var item in (field ?? "").Split(','))
            {
                var media = item.Trim().ToLowerInvariant();
                if (!HostProtocol.IsAllowedAccept(media, chat))
                    return null;
                accept.Add(media);
            }
        }

        var message = new HttpRequestMessage(method, target);
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        foreach (var media in accept) message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(media));
        if (session.Count == 1) message.Headers.Add("x-opencode-session", session[0]);
        if (chat)
        {
            message.Content = new StreamContent(request.Body);
            message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            message.Content.Headers.ContentLength = request.ContentLength;
        }
        return message;
    }
}
