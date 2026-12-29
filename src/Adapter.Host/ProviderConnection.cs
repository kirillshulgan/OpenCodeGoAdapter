using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using IPNetwork = System.Net.IPNetwork;

namespace OpenCodeGoAdapter.Host;

internal static class ProviderConnection
{
    // Only public unicast. Reject special-use, transition, documentation and platform addresses.
    private static readonly IPNetwork[] Excluded =
    [
        IPNetwork.Parse("0.0.0.0/8"), IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("100.64.0.0/10"),
        IPNetwork.Parse("127.0.0.0/8"), IPNetwork.Parse("169.254.0.0/16"), IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.0.0.0/24"), IPNetwork.Parse("192.0.2.0/24"), IPNetwork.Parse("192.88.99.0/24"),
        IPNetwork.Parse("192.168.0.0/16"), IPNetwork.Parse("198.18.0.0/15"), IPNetwork.Parse("198.51.100.0/24"),
        IPNetwork.Parse("203.0.113.0/24"), IPNetwork.Parse("224.0.0.0/3"), IPNetwork.Parse("168.63.129.16/32"),
        IPNetwork.Parse("2001::/23"), IPNetwork.Parse("2001:db8::/32"), IPNetwork.Parse("2002::/16"),
        IPNetwork.Parse("3fff::/20")
    ];
    private static readonly IPNetwork GlobalV6 = IPNetwork.Parse("2000::/3");

    internal static bool IsPublic(IPAddress address) =>
        (address.AddressFamily == AddressFamily.InterNetwork ||
            (GlobalV6.Contains(address) && address.ScopeId == 0)) &&
        !Excluded.Any(range => range.Contains(address));

    internal static SocketsHttpHandler CreateHandler() => CreateHandler(Dns.GetHostAddressesAsync);

    internal static SocketsHttpHandler CreateHandler(Func<string, CancellationToken, Task<IPAddress[]>> resolve) => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        ActivityHeadersPropagator = null,
        AutomaticDecompression = DecompressionMethods.None,
        // A fresh HTTP/1.1 connection avoids transparent retries on stale pooled sockets.
        PooledConnectionLifetime = TimeSpan.Zero,
        ConnectTimeout = TimeSpan.FromSeconds(30),
        MaxResponseDrainSize = 0,
        ConnectCallback = (context, token) => ConnectAsync(context, resolve, token)
    };

    internal static void ValidateAddresses(IPAddress[] addresses, IEnumerable<IPAddress> local)
    {
        if (addresses.Length == 0 || addresses.Any(ip => !IsPublic(ip)) || addresses.Intersect(local).Any())
            throw new HttpRequestException("Provider address not allowed.");
    }

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context,
        Func<string, CancellationToken, Task<IPAddress[]>> resolve, CancellationToken token)
    {
        var endpoint = context.DnsEndPoint;
        var target = context.InitialRequestMessage.RequestUri!;
        if (target.Scheme != Uri.UriSchemeHttps || endpoint.Port != target.Port ||
            !endpoint.Host.Equals(target.IdnHost, StringComparison.OrdinalIgnoreCase))
            throw new HttpRequestException("Unexpected endpoint.");

        var addresses = await resolve(endpoint.Host, token);
        var local = NetworkInterface.GetAllNetworkInterfaces()
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address);
        ValidateAddresses(addresses, local);

        // No second DNS lookup. TLS and certificate-name validation still use the original hostname.
        return await OpenSocketAsync(addresses, endpoint.Port, token);
    }

    internal static async ValueTask<Stream> OpenSocketAsync(IPAddress[] addresses, int port, CancellationToken token)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, port, token);
            if (socket.RemoteEndPoint is not IPEndPoint peer || peer.Port != port ||
                !addresses.Contains(peer.Address.IsIPv4MappedToIPv6 ? peer.Address.MapToIPv4() : peer.Address))
                throw new HttpRequestException("Unexpected peer.");
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
