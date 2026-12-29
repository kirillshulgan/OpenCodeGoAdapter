using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

namespace HostEndToEnd;

internal static class TestTls
{
    public const string Provider = "provider.invalid";
    public const string Ingress = "ingress.invalid";
    public const string Base = "https://" + Provider + "/test/v1/";

    public static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    public static X509Certificate2 Certificate(string name)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(name);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5),
            DateTimeOffset.UtcNow.AddHours(1));
        return X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pkcs12), null);
    }

    public static WebApplicationBuilder Builder()
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelCore().UseSockets().UseKestrelHttpsConfiguration();
        return builder;
    }

    // No DNS, proxy, system trust changes or permissive certificate callbacks.
    // The original URI, SNI and certificate hostname checks stay intact.
    public static void Connect(SocketsHttpHandler handler, string name, int port, X509Certificate2 certificate,
        Action count)
    {
        handler.UseProxy = false;
        handler.PooledConnectionLifetime = TimeSpan.Zero;
        handler.SslOptions.CertificateChainPolicy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust, CustomTrustStore = { certificate },
            RevocationMode = X509RevocationMode.NoCheck, DisableCertificateDownloads = true
        };
        handler.ConnectCallback = async (context, token) =>
        {
            count();
            if (context.DnsEndPoint.Host != name || context.DnsEndPoint.Port != 443 ||
                context.InitialRequestMessage.RequestUri?.Scheme != Uri.UriSchemeHttps)
                throw new HttpRequestException("Unexpected test destination.");
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(IPAddress.Loopback, port, token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch { socket.Dispose(); throw; }
        };
    }
}
