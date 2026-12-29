using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using OpenCodeGoAdapter.Proxy;
using static HostEndToEnd.Scenario;

namespace HostEndToEnd;

internal sealed class ComposeChecks(DirectoryInfo root, string repository)
{
    private readonly string _device = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly string _key = TestProvider.Secret();
    private readonly string _marker = TestProvider.Secret();
    private readonly int _port = TestTls.FreePort();
    private readonly string _project = "host52-" + Guid.NewGuid().ToString("N");
    private readonly Dictionary<string, HashSet<string>> _baseline = new();
    private const string Overlay = "tests/HostEndToEnd/compose.fixture.yaml";
    private const string Config = "adapterhost.local.json";

    public static async Task RunAsync()
    {
        var repo = new DirectoryInfo(Environment.CurrentDirectory);
        while (repo != null && !(File.Exists(Path.Combine(repo.FullName, Overlay)) &&
            File.Exists(Path.Combine(repo.FullName, "compose.yaml")))) repo = repo.Parent;
        if (repo == null) throw new InvalidOperationException("Run inside the repository");
        var root = Directory.CreateTempSubdirectory("Host52-");
        var test = new ComposeChecks(root, repo.FullName);
        try
        {
            using var certificate = test.Prepare();
            using var client = test.Client(certificate);
            try { await test.ExerciseAsync(client); }
            finally { await test.ComposeAsync("down", "--rmi", "local", "--timeout", "20"); }
        }
        finally { root.Delete(true); }
        Console.WriteLine("PASS Compose 5.2: TLS, isolation, SSE, failure, cancellation, stop and rollback");
    }

    private X509Certificate2 Prepare()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        void Save(string name, string value)
        {
            var path = Path.Combine(root.FullName, name);
            File.WriteAllText(path, value);
            // This disposable directory is 0700. Bind mounts must be readable by the container UIDs.
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.OtherRead | UnixFileMode.GroupRead);
        }
        Save("fullchain.pem", cert.ExportCertificatePem());
        Save("privkey.pem", key.ExportPkcs8PrivateKeyPem());
        Save("revoked.json", """{"ListenUrl":"http://127.0.0.1:5160","Devices":[]}""");
        Save(Config, JsonSerializer.Serialize(new
        {
            ListenUrl = "http://127.0.0.1:5160",
            Devices = new[] { new { TokenSha256 = ComposeProvider.Hash(_device),
                Permissions = new[] { new { Operation = "chat", TargetUrl = ComposeProvider.Target } } } }
        }));
        return X509CertificateLoader.LoadCertificate(cert.RawData);
    }

    private HttpClient Client(X509Certificate2 cert) => new(new SocketsHttpHandler
    {
        UseProxy = false, AllowAutoRedirect = false, MaxResponseDrainSize = 0,
        PooledConnectionLifetime = TimeSpan.Zero,
        SslOptions = new SslClientAuthenticationOptions
        {
            CertificateChainPolicy = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust, CustomTrustStore = { cert },
                RevocationMode = X509RevocationMode.NoCheck, DisableCertificateDownloads = true
            }
        }
    }) { BaseAddress = new Uri($"https://127.0.0.1:{_port}"), Timeout = TimeSpan.FromSeconds(12) };

    private void NoMarkers(string text)
    {
        Check(!text.Contains(_key) && !text.Contains(_device) && !text.Contains(_marker) &&
            !text.Contains("BEGIN PRIVATE KEY"), "Test secret or message in diagnostics");
    }

    private async Task<string> DockerAsync(params string[] args)
    {
        var start = new ProcessStartInfo("docker")
        {
            WorkingDirectory = repository, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment["ADAPTERHOST_SECRETS_DIR"] = root.FullName;
        start.Environment["ADAPTERHOST_BIND_IP"] = "127.0.0.1";
        start.Environment["ADAPTERHOST_HTTPS_PORT"] = _port.ToString();
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(4)); }
        finally { if (!process.HasExited) process.Kill(true); }
        var stdout = await output;
        var stderr = await errors;
        NoMarkers(stdout);
        NoMarkers(stderr);
        Check(process.ExitCode == 0, $"docker {args[0]} {args[^1]} failed ({process.ExitCode}): " +
            string.Join(" ", stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(2)));
        return stdout.Trim();
    }

    private Task<string> ComposeAsync(params string[] args) =>
        DockerAsync(["compose", "-p", _project, "-f", "compose.yaml", .. args]);

    private async Task<string> IdAsync(string service)
    {
        var id = await ComposeAsync("ps", "-q", service);
        Check(id.Length == 64 && id.All(char.IsAsciiHexDigit), $"Missing {service} container");
        return id;
    }

    private async Task InspectAsync(string id, bool host, bool fixture = false)
    {
        using var data = JsonDocument.Parse(await DockerAsync("inspect", id));
        var container = data.RootElement[0];
        var config = container.GetProperty("HostConfig");
        Check(config.GetProperty("ReadonlyRootfs").GetBoolean() &&
            config.GetProperty("CapDrop").EnumerateArray().Any(x => x.GetString() == "ALL") &&
            config.GetProperty("SecurityOpt").EnumerateArray().Any(x => x.GetString()!.StartsWith("no-new-privileges")),
            "Missing container restrictions");
        var status = await DockerAsync("exec", id, "cat", "/proc/1/status");
        var uid = status.Split('\n').Single(l => l.StartsWith("Uid:")).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        Check(uid.Length == 5 && uid.Skip(1).All(s => s == uid[1]) && int.Parse(uid[1]) > 0 &&
            status.Split('\n').Any(l => l.StartsWith("CapEff:") && l[7..].Trim().All(c => c == '0')) &&
            status.Split('\n').Any(l => l.StartsWith("NoNewPrivs:") && l[11..].Trim() == "1"),
            "Unexpected process privileges");
        var mounts = container.GetProperty("Mounts").EnumerateArray().Where(m => m.GetProperty("Type").GetString() != "tmpfs").ToArray();
        string[] expected = host ? fixture ? ["/run/secrets/adapterhost.json", "/fixture"] : ["/run/secrets/adapterhost.json"]
            : ["/run/secrets/fullchain.pem", "/run/secrets/privkey.pem", "/etc/nginx/nginx.conf"];
        Check(mounts.All(m => !m.GetProperty("RW").GetBoolean()) &&
            mounts.Select(m => m.GetProperty("Destination").GetString()).Order().SequenceEqual(expected.Order()), "Mount isolation");
        foreach (var path in expected) await DockerAsync("exec", id, "sh", "-c", "test -r " + path);
        var published = await DockerAsync("port", id);
        Check(published == (host ? "" : $"8443/tcp -> 127.0.0.1:{_port}"), "Unexpected port published");
        // Docker may create mount points in the writable layer before starting PID 1.
        var changes = await ChangesAsync(id);
        var allowed = new HashSet<string> { "C /run", "A /run/secrets", "C /run/secrets", "C /etc", "C /etc/nginx" };
        foreach (var path in expected)
        {
            allowed.Add("A " + path);
            allowed.Add("C " + path);
        }
        Check(changes.IsSubsetOf(allowed), "Unexpected startup changes: " + string.Join(", ", changes.Except(allowed)));
        _baseline.Add(id, changes);
        await AuditAsync(id, host);
        Console.WriteLine($"PASS {(host ? "Host" : "Nginx")} UID {uid[1]}, no capabilities, read-only mounts, expected ports");
    }

    private async Task PermissionsAsync(HttpClient client, bool revoked = false)
    {
        async Task Expect(string path, int status, string? device, string? target = null)
        {
            using var request = new HttpRequestMessage(target == null ? HttpMethod.Get : HttpMethod.Post, path);
            if (device != null) request.Headers.Authorization = new("Bearer", device);
            if (target != null) request.Headers.Add(HostProtocol.TargetHeader, target);
            using var response = await client.SendAsync(request);
            Check((int)response.StatusCode == status, $"{path}: expected {status}, received {(int)response.StatusCode}");
        }
        await Expect("/internal/health", 404, null);
        await Expect(HostProtocol.StatusPath, 401, null);
        await Expect(HostProtocol.StatusPath, 401, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        if (revoked)
        {
            await Expect(HostProtocol.StatusPath, 401, _device);
            await Expect("/host/v1/check/chat", 401, _device, ComposeProvider.Target);
            Console.WriteLine("PASS revoked device: status 401, check chat 401");
            return;
        }
        await Expect(HostProtocol.StatusPath, 200, _device);
        await Expect("/host/v1/check/chat", 204, _device, ComposeProvider.Target);
        await Expect("/host/v1/check/models", 403, _device, TestTls.Base + "models");
        Console.WriteLine("PASS TLS status 401/401/200, check chat 204, models 403, private health 404");
    }

    private async Task<HttpResponseMessage> SendAsync(HttpClient client, string model)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/host/v1/chat/completions");
        request.Headers.Authorization = new("Bearer", _device);
        request.Headers.Add(HostProtocol.TargetHeader, ComposeProvider.Target);
        request.Headers.Add(HostProtocol.KeyHeader, _key);
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Content = new StringContent(JsonSerializer.Serialize(new { model, stream = true,
            proof = ComposeProvider.Hash(_key), messages = new[] { new { role = "user", content = _marker } } }),
            Encoding.UTF8, "application/json");
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Check(response.Headers.GetValues(HostProtocol.SourceHeader).Single() == "provider", "Missing provider provenance");
        return response;
    }

    private static async Task<Stream> PrefixAsync(HttpResponseMessage response)
    {
        Check(response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentType?.MediaType == "text/event-stream",
            "Expected SSE");
        var stream = await response.Content.ReadAsStreamAsync();
        var prefix = new byte[TestProvider.Split];
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        await stream.ReadExactlyAsync(prefix, limit.Token);
        Check(prefix.AsSpan().SequenceEqual(TestProvider.Events.AsSpan(0, prefix.Length)), "SSE prefix changed");
        return stream;
    }

    private async Task<HashSet<string>> ChangesAsync(string id) =>
        (await DockerAsync("diff", id)).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.Ordinal);

    private async Task AuditAsync(string id, bool host)
    {
        await DockerAsync("logs", id);
        Check(_baseline[id].SetEquals(await ChangesAsync(id)), "Unexpected filesystem changes since startup");
        var files = await DockerAsync("exec", id, "find", "/tmp", "-type", "f");
        Check(files == (host ? "" : "/tmp/nginx.pid"), "Unexpected temporary files: " + files);
        if (!host) Check(await DockerAsync("exec", id, "cat", "/tmp/nginx.pid") == "1", "Changed Nginx pid file");
    }

    private async Task ExerciseAsync(HttpClient client)
    {
        await ComposeAsync("up", "--build", "-d", "--wait", "--wait-timeout", "60");
        var original = await IdAsync("adapterhost");
        var ingress = await IdAsync("ingress");
        await InspectAsync(ingress, false);
        await InspectAsync(original, true);
        var image = await DockerAsync("inspect", "-f", "{{.Image}}", original);
        using (var invalid = TestTls.Certificate("unrelated.invalid"))
        using (var untrusted = Client(invalid))
        {
            try
            {
                using var unexpected = await untrusted.GetAsync(HostProtocol.StatusPath);
                throw new InvalidOperationException("Untrusted certificate was accepted");
            }
            catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.SecureConnectionError)
            { Console.WriteLine("PASS unrelated TLS trust rejected"); }
        }
        await PermissionsAsync(client);
        await AuditAsync(original, true);
        await AuditAsync(ingress, false);

        // Copy only test runtime files to a separate read-only mount, never the secrets directory.
        var dir = root.CreateSubdirectory("fixture").FullName;
        foreach (var name in new[] { "HostEndToEnd.dll", "HostEndToEnd.runtimeconfig.json", "HostEndToEnd.deps.json",
            "Adapter.Core.dll", "Adapter.Server.dll" })
            File.Copy(Path.Combine(AppContext.BaseDirectory, name), Path.Combine(dir, name));
        await DockerAsync("cp", original + ":/app/AdapterHost.dll", Path.Combine(dir, "AdapterHost.dll"));
        await ComposeAsync("-f", Overlay, "up", "--no-build", "--force-recreate", "-d", "--wait", "--wait-timeout", "60");
        var host = await IdAsync("adapterhost");
        ingress = await IdAsync("ingress");
        await InspectAsync(host, true, true);
        await InspectAsync(ingress, false);
        await PermissionsAsync(client);

        async Task AuditPairAsync()
        {
            await AuditAsync(host, true);
            await AuditAsync(ingress, false);
        }
        using (var success = await SendAsync(client, "stream"))
        {
            var stream = await PrefixAsync(success);
            await DockerAsync("exec", host, "touch", "/tmp/release");
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(7));
            var tail = new byte[TestProvider.Events.Length - TestProvider.Split];
            await stream.ReadExactlyAsync(tail, limit.Token);
            Check(tail.AsSpan().SequenceEqual(TestProvider.Events.AsSpan(TestProvider.Split)) &&
                await stream.ReadAsync(new byte[1], limit.Token) == 0, "SSE tail or EOF changed");
            Console.WriteLine($"PASS gated SSE: {TestProvider.Split} bytes before release, {TestProvider.Events.Length} total, DONE + EOF");
        }
        await AuditPairAsync();
        using (var failure = await SendAsync(client, "error"))
            Check((int)failure.StatusCode == 503 && await failure.Content.ReadAsStringAsync() == "test unavailable", "Provider error");
        await AuditPairAsync();
        using (var cancelled = await SendAsync(client, "cancel")) await PrefixAsync(cancelled);
        var watch = Stopwatch.StartNew();
        while (!(await DockerAsync("logs", host)).Contains("PASS provider closed cancel"))
        {
            Check(watch.Elapsed < TimeSpan.FromSeconds(12), "Client cancellation did not reach provider");
            await Task.Delay(150);
        }
        await AuditPairAsync();
        Console.WriteLine("PASS provider 503 and downstream cancellation, no test markers in logs, no new files");
        using (var interrupt = await SendAsync(client, "shutdown"))
        {
            var stream = await PrefixAsync(interrupt);
            await ComposeAsync("-f", Overlay, "stop", "-t", "20", "adapterhost");
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            try { Check(await stream.ReadAsync(new byte[1], limit.Token) == 0, "Unexpected bytes after stop"); }
            catch (IOException) { /* An aborted chunked response is expected. */ }
            var logs = await DockerAsync("logs", host);
            Check(logs.Contains("Fixture stopped: 4 calls, 4 connections") &&
                await DockerAsync("inspect", "-f", "{{.State.ExitCode}}", host) == "0", "Fixture shutdown or replay");
        }
        await AuditAsync(ingress, false);
        // Recreate file-backed secrets rather than editing an active bind mount in place.
        await ComposeAsync("-f", Overlay, "down", "--timeout", "20");
        var current = Path.Combine(root.FullName, Config);
        var backup = Path.Combine(root.FullName, "original.json");
        File.Move(current, backup);
        File.Move(Path.Combine(root.FullName, "revoked.json"), current);
        await ComposeAsync("up", "--no-build", "-d", "--wait", "--wait-timeout", "60");
        await PermissionsAsync(client, revoked: true);
        await AuditRevokedAsync();
        await ComposeAsync("down", "--timeout", "20");
        File.Move(current, Path.Combine(root.FullName, "revoked.json"));
        File.Move(backup, current);
        await ComposeAsync("up", "--no-build", "--force-recreate", "-d", "--wait", "--wait-timeout", "60");
        var restored = await IdAsync("adapterhost");
        Check(restored != host && await DockerAsync("inspect", "-f", "{{.Image}}", restored) == image,
            "Original image not restored");
        await InspectAsync(restored, true);
        await PermissionsAsync(client);
        await ComposeAsync("stop", "-t", "20", "adapterhost");
        Check((await DockerAsync("logs", restored)).Contains("AdapterHost stopped.") &&
            await DockerAsync("inspect", "-f", "{{.State.ExitCode}}", restored) == "0", "Production shutdown");
        Console.WriteLine("PASS four POSTs, no replay, SIGTERM and rollback to original image and configuration");

        async Task AuditRevokedAsync()
        {
            await DockerAsync("logs", await IdAsync("adapterhost"));
            await DockerAsync("logs", await IdAsync("ingress"));
        }
    }
}
