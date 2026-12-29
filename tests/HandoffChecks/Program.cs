using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Credentials;

// Only the worker and its CLI child may share the test console. Never send input to the caller.
if (args is ["--worker", var desktop, var cli, var directory])
{
    var report = Path.Combine(directory, "result.txt");
    try
    {
        ConsoleProbe.CheckOwner(0);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(105));
        await RunAsync(desktop, cli, directory, line => File.AppendAllText(report, line + "\n"), limit.Token);
        return 0;
    }
    catch (Exception ex)
    {
        File.AppendAllText(report, $"FAIL {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}\n");
        return 1;
    }
}

var apps = args switch
{
    [] => new[] { "src/Adapter.Desktop/bin/Release/net10.0-windows10.0.19041.0/win-x64/AdapterDesktop.exe",
        "src/Adapter.CLI/bin/Release/net10.0/win-x64/AdapterCLI.exe" },
    [var folder] => new[] { Path.Combine(folder, "AdapterDesktop.exe"), Path.Combine(folder, "AdapterCLI.exe") },
    _ => throw new ArgumentException("Run from the repository root or pass the folder containing both EXEs.")
};
if (!apps.All(File.Exists)) throw new FileNotFoundException("Build the Release solution first.");
var root = Directory.CreateTempSubdirectory("AdapterHandoff-");
try
{
    var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
    if (Path.GetFileNameWithoutExtension(info.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        info.ArgumentList.Add(typeof(Program).Assembly.Location);
    info.ArgumentList.Add("--worker");
    foreach (var app in apps) info.ArgumentList.Add(Path.GetFullPath(app));
    info.ArgumentList.Add(root.FullName);
    using var worker = Process.Start(info)!;
    try { await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(120)); }
    finally
    {
        if (!worker.HasExited) { worker.Kill(true); await worker.WaitForExitAsync(); }
    }
    Console.Write(await File.ReadAllTextAsync(Path.Combine(root.FullName, "result.txt")));
    return worker.ExitCode;
}
finally { root.Delete(true); }

static void Check(bool valid, string message)
{
    if (!valid) throw new InvalidOperationException(message);
}

static async Task WaitAsync(Process owner, Func<bool> ready, string message, CancellationToken token)
{
    var watch = Stopwatch.StartNew();
    while (watch.Elapsed < TimeSpan.FromSeconds(15))
    {
        owner.Refresh();
        Check(!owner.HasExited, message + ": unexpected exit");
        if (ready()) return;
        await Task.Delay(75, token);
    }
    throw new TimeoutException(message);
}

static async Task RunAsync(string desktop, string cli, string root, Action<string> log, CancellationToken token)
{
    var paths = new ApplicationPaths(Path.Combine(root, "Общие данные"));
    using var host = new TcpListener(IPAddress.Loopback, 0);
    using var provider = new TcpListener(IPAddress.Loopback, 0);
    using var local = new TcpListener(IPAddress.Loopback, 0);
    host.Start();
    provider.Start();
    local.Start();
    var url = "http://" + local.LocalEndpoint;
    var pending = new Dictionary<string, string>();
    ProfileSettings Profile(string id, RouteMode mode, string upstream) => new()
    {
        Id = id, Url = $"{url}/{id}/v1", UpstreamBaseUrl = upstream, RouteMode = mode,
        LocalKeyEnv = ProfileStore.AddSecret(pending, CredentialService.GenerateLocalKey()),
        KeyEnvs = [ProfileStore.AddSecret(pending, CredentialService.GenerateLocalKey())]
    };
    var profiles = new ProfileStore(paths).Save([
        Profile("remote", RouteMode.AdapterHost, "https://provider.invalid/v1/"),
        Profile("direct", RouteMode.Direct, $"https://{provider.LocalEndpoint}/v1/")], pending);
    var saved = HostConnection.Create("https://" + host.LocalEndpoint, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
    var store = new HostConnectionStore(paths);
    store.Save(saved, null, token);
    var shared = Path.Combine(paths.DirectoryPath, "settings.json");
    File.WriteAllText(shared, """{"SchemaVersion":2,"Language":"en","PrimaryRouteMode":"AdapterHost"}""");
    File.WriteAllText(paths.SettingsPath, """{"DisplayMode":"Dashboard","RefreshIntervalMs":100}""");
    File.WriteAllText(Path.Combine(paths.DirectoryPath, "desktopsettings.json"),
        """{"Theme":"Light","CloseToTray":false,"StartInTray":false}""");
    string[] Snapshot(bool all) => Directory.GetFiles(paths.DirectoryPath, "*", SearchOption.AllDirectories)
        .Where(f => all || f != shared && f != paths.SettingsPath).Order()
        .Select(f => f + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f)))).ToArray();
    var initial = Snapshot(false);
    using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(8) };
    local.Stop();

    Process Start(string exe, bool duplicate = false, bool automatic = false)
    {
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = root,
            CreateNoWindow = duplicate || exe == desktop, RedirectStandardError = duplicate && exe == cli };
        if (info.RedirectStandardError) info.StandardErrorEncoding = Encoding.UTF8;
        if (automatic) info.ArgumentList.Add("--autostart");
        info.ArgumentList.Add("--data-directory");
        info.ArgumentList.Add(duplicate ? Path.Combine(paths.DirectoryPath, ".") : paths.DirectoryPath);
        info.Environment.Clear();
        foreach (var name in new[] { "SystemRoot","WINDIR","TEMP","TMP","USERPROFILE","LOCALAPPDATA",
            "ProgramFiles","ProgramData","DOTNET_ROOT","DOTNET_ROOT_X64" })
            if (Environment.GetEnvironmentVariable(name) is { } value) info.Environment[name] = value;
        info.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = Path.Combine(root, "native");
        info.Environment["OpenCodeAdapter__ListenUrl"] = url;
        info.Environment["OpenCodeAdapter__UpstreamBaseUrl"] = "https://provider.invalid/v1/";
        return Process.Start(info)!;
    }

    async Task HealthAsync(Process process)
    {
        using var response = await client.GetAsync(url + "/health", token);
        using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        using var contender = new ApplicationInstance(() => paths);
        Check(!process.HasExited && contender.ExitCode == ApplicationInstance.AlreadyRunning &&
            response.StatusCode == HttpStatusCode.OK &&
            body.RootElement.GetProperty("status").GetString() == "ok", "Lost active owner");
    }

    async Task RejectAsync(Process owner, string exe, bool automatic, bool english)
    {
        var before = Snapshot(true);
        using var other = Start(exe, true, automatic);
        try
        {
            if (exe == desktop && !automatic)
            {
                await WaitAsync(other, () => other.MainWindowTitle == "OpenCode Go Adapter", "Duplicate warning", token);
                Check(other.CloseMainWindow(), "Close duplicate warning");
            }
            await other.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(12), token);
            Check(other.ExitCode == ApplicationInstance.AlreadyRunning, "Expected duplicate exit 2");
            if (exe == cli) Check((await other.StandardError.ReadToEndAsync(token))
                .Contains(english ? "already using" : "уже работает"), "CLI rejection language");
            Check(before.SequenceEqual(Snapshot(true)), "Duplicate changed owner's data");
            await HealthAsync(owner);
        }
        finally { await CleanupAsync(other); }
    }

    async Task<HttpResponseMessage> RequestAsync(int index, string path, int key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, profiles[index].Settings.Url + path);
        request.Headers.Authorization = new("Bearer", profiles[key].LocalKey);
        return await client.SendAsync(request, token);
    }

    async Task CheckRouteAsync(int index, TcpListener destination)
    {
        using var wrong = await RequestAsync(index, "/keys/usage", 1 - index);
        using var valid = await RequestAsync(index, "/keys/usage", index);
        Check(wrong.StatusCode == HttpStatusCode.Unauthorized && valid.StatusCode == HttpStatusCode.OK,
            "Profile key isolation failed");
        using var pool = JsonDocument.Parse(await valid.Content.ReadAsByteArrayAsync(token));
        Check(pool.RootElement.GetArrayLength() == 1 && pool.RootElement[0].GetProperty("slot").GetInt32() == 1,
            "Unexpected profile key pool");
        Check(!host.Pending() && !provider.Pending(), "Unexpected connection before models");
        // Identify the actual target by its socket. End TLS before HTTP, without installing certificates.
        var models = RequestAsync(index, "/models", index);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        using (var socket = await destination.AcceptTcpClientAsync(timeout.Token))
        {
            var record = new byte[1];
            await socket.GetStream().ReadExactlyAsync(record, timeout.Token);
            Check(record[0] == 0x16, "Expected TLS handshake");
        }
        using var response = await models;
        Check(response.StatusCode == HttpStatusCode.BadGateway && !host.Pending() && !provider.Pending(),
            "Expected controlled TLS disconnect without retry or bypass");
    }

    foreach (var stage in new[] { "Desktop EN", "CLI", "Desktop RU" })
    {
        var terminal = stage == "CLI";
        var english = stage != "Desktop RU";
        using var owner = Start(terminal ? cli : desktop);
        try
        {
            if (terminal)
            {
                await WaitAsync(owner, () => ConsoleProbe.Contains("RUNNING") &&
                    ConsoleProbe.Contains("Via AdapterHost · " + url + "/remote/v1") &&
                    ConsoleProbe.Contains("Direct · " + url + "/direct/v1") &&
                    ConsoleProbe.Contains("configured, not checked"), "CLI routes", token);
            }
            else
            {
                await WaitAsync(owner, () =>
                {
                    if (owner.MainWindowHandle == IntPtr.Zero) return false;
                    var window = AutomationElement.FromHandle(owner.MainWindowHandle);
                    var control = window.FindFirst(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.AutomationIdProperty, "OverviewHost"));
                    return control?.Current.Name == (english ? "AdapterHost: configured, not checked" :
                        "AdapterHost: настроен, связь не проверена");
                }, "Desktop overview " + stage, token);
            }
            await HealthAsync(owner);
            await RejectAsync(owner, cli, false, english);
            await RejectAsync(owner, desktop, false, english);
            await RejectAsync(owner, desktop, true, english);
            await CheckRouteAsync(0, host);
            await CheckRouteAsync(1, provider);
            if (terminal)
            {
                ConsoleProbe.Send(owner.Id, ConsoleKey.F6, 0, false);
                await WaitAsync(owner, () => ConsoleProbe.Contains("РАБОТАЕТ"), "CLI language switch", token);
                ConsoleProbe.Send(owner.Id, ConsoleKey.F10, 0, false);
                await WaitAsync(owner, () => ConsoleProbe.Contains("Завершить работу приложения?"), "CLI exit prompt", token);
                ConsoleProbe.Send(owner.Id, ConsoleKey.Enter, 0, false);
            }
            else Check(owner.CloseMainWindow(), "Close Desktop normally");
            await owner.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(12), token);
            Check(owner.ExitCode == 0 && initial.SequenceEqual(Snapshot(false)), "Owner exit or protected files changed");
            using var settings = JsonDocument.Parse(File.ReadAllBytes(shared));
            Check(settings.RootElement.GetProperty("Language").GetString() == (stage == "Desktop EN" ? "en" : "ru") &&
                settings.RootElement.GetProperty("PrimaryRouteMode").GetString() == "AdapterHost" &&
                store.Load()?.Revision == saved.Revision, "Shared settings or Host revision changed");
            using var released = new ApplicationInstance(() => paths);
            Check(released.ExitCode == 0, "Directory still owned");
            log($"PASS {stage} PID {owner.Id}: health, Host + Direct TLS paths, three rejections (2), data intact, exit 0");
        }
        finally { await CleanupAsync(owner); }
    }
    log("PASS HandoffChecks: Desktop -> CLI (F6, F10) -> Desktop, 9 duplicate starts, shared DPAPI generation");
}

static async Task CleanupAsync(Process child)
{
    if (child.HasExited) return;
    child.Kill(entireProcessTree: true);
    await child.WaitForExitAsync();
}
