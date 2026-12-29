using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using OpenCodeGoAdapter.Credentials;

namespace OpenCodeGoAdapter.Proxy;

public enum HostCheckStatus
{
    Success, NewTokenRequired, InvalidTarget, Unauthorized, Forbidden, Incompatible,
    InvalidResponse, Unreachable, Timeout, StorageFailed, UnsupportedPlatform, ActiveRequests, HostError
}

public readonly record struct HostCheckResult(HostCheckStatus Status, HostOperation? Operation = null);
public sealed record HostObservation(HostCheckStatus Status, DateTimeOffset At);
public readonly record struct HostPermission(HostOperation Operation, Uri Target)
{
    public static HostPermission[] ForEndpoint(Uri provider, bool goUsage)
    {
        HostPermission models = new(HostOperation.Models, UpstreamTarget.Build(HostOperation.Models, provider));
        HostPermission chat = new(HostOperation.Chat, UpstreamTarget.Build(HostOperation.Chat, provider));
        return goUsage ? [models, chat, new(HostOperation.GoUsage, UpstreamTarget.Build(HostOperation.GoUsage))]
            : [models, chat];
    }
}

/// <summary>Loaded on demand, independently of provider options, profiles and the startup wizard.</summary>
public sealed class HostConnectionService
{
    public const string HttpClientName = "AdapterHost";
    private const int MaxStatusBytes = 4096;
    private sealed record StatusBody(string Version, int ProtocolVersion);
    private static readonly JsonSerializerOptions StatusJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        MaxDepth = 8
    };
    private readonly HostConnectionStore _store;
    private readonly IHttpClientFactory _clients;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _requests = new();
    private int _active;
    private volatile HostConnection? _current;
    public HostConnection? Current => _current;
    private volatile HostActivity _activity = new(false, null);
    public sealed record HostActivity(bool Configured, HostObservation? Last);

    // No background probes. A draft, cancelled check or old in-flight request cannot affect a new Host.
    // The UI must not wait for the storage lock while DPAPI commits a replacement.
    public HostActivity Activity => _activity;

    private void Observe(HostConnection connection, HostCheckStatus status)
    {
        lock (_requests)
            if (_current == connection) _activity = new(true, new(status, DateTimeOffset.UtcNow));
    }

    // Capture once per logical request. Never send provider credentials to an unsaved draft.
    public AdapterHostTransport? CaptureTransport() =>
        _current is { } connection ? new AdapterHostTransport(_clients, connection, Observe) : null;

    // Count the entire HTTP request, including body reads, retries and streaming, not just SendAsync.
    internal AdapterHostTransport? CaptureTransport(HttpResponse response)
    {
        lock (_requests)
        {
            var transport = CaptureTransport();
            if (transport == null) return null;
            response.OnCompleted(() =>
            {
                lock (_requests) _active--;
                return Task.CompletedTask;
            });
            _active++;
            return transport;
        }
    }

    public bool ReadFailed { get; }
    public event Action? SettingsChanged;

    public HostConnectionService(HostConnectionStore store, IHttpClientFactory clients)
    {
        _store = store;
        _clients = clients;
        try { _current = store.Load(); }
        catch (Exception ex) when (IsStorageError(ex)) { ReadFailed = true; }
        _activity = new(_current != null, null);
    }

    private static bool IsStorageError(Exception ex) => ex is IOException or InvalidDataException
        or UnauthorizedAccessException or CryptographicException or JsonException or PlatformNotSupportedException;

    // An empty permission list tests the device alone. For a route, pass its exact operation URLs.
    public Task<HostCheckResult> CheckAsync(HostConnection draft, IReadOnlyList<HostPermission> permissions,
        CancellationToken token) => ApplyAsync(draft, permissions.ToArray(), false, token);

    public Task<HostCheckResult> SaveAsync(HostConnection draft, IReadOnlyList<HostPermission> permissions,
        CancellationToken token) => ApplyAsync(draft, permissions.ToArray(), true, token);

    public Task<HostCheckResult> SaveWhenIdleAsync(HostConnection draft, IReadOnlyList<HostPermission> permissions,
        CancellationToken token) => ApplyAsync(draft, permissions.ToArray(), true, token, requireIdle: true);

    private async Task<HostCheckResult> ApplyAsync(HostConnection draft, HostPermission[] permissions,
        bool save, CancellationToken token, bool requireIdle = false)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var previous = _current;
            if (previous != null && draft.ReusesTokenOnDifferentHost(previous))
                return new(HostCheckStatus.NewTokenRequired);
            if (save && !OperatingSystem.IsWindows()) return new(HostCheckStatus.UnsupportedPlatform);
            if (save && ReadFailed) return new(HostCheckStatus.StorageFailed);
            var result = await VerifyAsync(draft, permissions, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            Observe(draft, result.Status);
            if (!save || result.Status != HostCheckStatus.Success || draft == previous) return result;
            // A request can begin while the new device is being verified. Check again at commit.
            lock (_requests)
            {
                if (requireIdle && _active != 0) return new(HostCheckStatus.ActiveRequests);
                try { _store.Save(draft, previous, token); }
                catch (Exception ex) when (IsStorageError(ex)) { return new(HostCheckStatus.StorageFailed); }
                _current = draft;
                _activity = new(true, new(HostCheckStatus.Success, DateTimeOffset.UtcNow));
            }
        }
        finally { _gate.Release(); }

        if (SettingsChanged is { } handlers)
            foreach (Action handler in handlers.GetInvocationList())
            {
                try { handler(); }
                catch (Exception) { /* An observer cannot roll back an already committed generation. */ }
            }
        return new(HostCheckStatus.Success);
    }

    private async Task<HostCheckResult> VerifyAsync(HostConnection draft, HostPermission[] permissions,
        CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        using var client = _clients.CreateClient(HttpClientName);
        HostOperation? operation = null;
        try
        {
            using var status = HostProtocol.CreateStatusRequest();
            var result = await SendAsync(client, draft, status, true, deadline.Token).ConfigureAwait(false);
            if (result != HostCheckStatus.Success) return new(result);
            foreach (var permission in permissions)
            {
                operation = permission.Operation;
                if (permission.Target is not { IsAbsoluteUri: true }) return new(HostCheckStatus.InvalidTarget, operation);
                using var check = HostProtocol.CreateCheckRequest(permission.Operation, permission.Target);
                result = await SendAsync(client, draft, check, false, deadline.Token).ConfigureAwait(false);
                if (result != HostCheckStatus.Success) return new(result, operation);
            }
            return new(HostCheckStatus.Success);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return new(HostCheckStatus.Timeout, operation); }
        catch (ArgumentException) { return new(HostCheckStatus.InvalidTarget, operation); }
        catch (JsonException) { return new(HostCheckStatus.InvalidResponse, operation); }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return new(HostCheckStatus.Unreachable, operation);
        }
    }

    private static async Task<HostCheckStatus> SendAsync(HttpClient client, HostConnection connection,
        HttpRequestMessage request, bool status, CancellationToken token)
    {
        connection.Authorize(request);
        request.Version = HttpVersion.Version11;
        request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        if (!response.Headers.TryGetValues(HostProtocol.SourceHeader, out var sources) ||
            HostProtocol.ReadSource(sources.ToArray()) != ResponseSource.Host ||
            response.Content.Headers.ContentEncoding.Count != 0)
            return HostCheckStatus.InvalidResponse;
        if (response.StatusCode == HttpStatusCode.Unauthorized) return HostCheckStatus.Unauthorized;
        if (response.StatusCode == HttpStatusCode.Forbidden) return HostCheckStatus.Forbidden;
        if (!status) return response.StatusCode == HttpStatusCode.NoContent
            ? HostCheckStatus.Success : HostCheckStatus.InvalidResponse;
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > MaxStatusBytes)
            return HostCheckStatus.InvalidResponse;

        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var bytes = new byte[MaxStatusBytes + 1];
        var size = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, token)
            .ConfigureAwait(false);
        if (size > MaxStatusBytes) return HostCheckStatus.InvalidResponse;
        var body = JsonSerializer.Deserialize<StatusBody>(bytes.AsSpan(0, size), StatusJson);
        if (string.IsNullOrWhiteSpace(body?.Version)) return HostCheckStatus.InvalidResponse;
        return body.ProtocolVersion == HostProtocol.Version ? HostCheckStatus.Success : HostCheckStatus.Incompatible;
    }
}
