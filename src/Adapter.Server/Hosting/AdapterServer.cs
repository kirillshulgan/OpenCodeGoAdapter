using System.Collections.Immutable;
using Microsoft.Extensions.Logging.Abstractions;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Localization;
using OpenCodeGoAdapter.Logging;
using OpenCodeGoAdapter.Metrics;

namespace OpenCodeGoAdapter.Hosting;

public enum ServerState { SetupRequired, Stopped, Starting, Running, Stopping, Error }

public sealed record ServerSnapshot(ServerState State, ImmutableArray<string> Addresses,
    string? ErrorKey = null, string? FailedAddress = null);

/// <summary>One process owns history. Each start owns a fresh Kestrel host and its subscriptions.</summary>
public sealed class AdapterServer(
    Func<WebApplicationBuilder> createBuilder,
    Action<IServiceCollection>? configureServices = null,
    Func<IServiceProvider, string, CancellationToken, Task<bool>>? setup = null,
    ApplicationPaths? dataPaths = null) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private WebApplication? _app;
    private AdapterProfile[] _previous = [];
    private ConsoleSettingsService? _settings;
    private ServerSnapshot _snapshot = new(ServerState.Stopped, []);
    private bool _disposed;
    private Task? _disposal;

    public ServerSnapshot Snapshot => Volatile.Read(ref _snapshot);
    public LocalizationService Language { get; } = new(NullLogger<LocalizationService>.Instance);
    public MetricsCollector? Metrics { get; private set; }
    public LogBuffer? History { get; private set; }
    public ConsoleSettingsService? Settings => _settings;
    public IServiceProvider? RunningServices => Volatile.Read(ref _app)?.Services;

    private ServerSnapshot Publish(ServerState state, ImmutableArray<string> addresses = default,
        string? error = null, string? failedAddress = null)
    {
        var next = new ServerSnapshot(state, addresses.IsDefault ? [] : addresses, error, failedAddress);
        Volatile.Write(ref _snapshot, next);
        return next;
    }

    public Task<ServerSnapshot> StartAsync(CancellationToken token = default) => ExecuteAsync(true, false, token);
    public Task<ServerSnapshot> RestartAsync(CancellationToken token = default) => ExecuteAsync(true, true, token);
    public Task<ServerSnapshot> StopAsync(CancellationToken token = default) => ExecuteAsync(false, true, token);

    private async Task<ServerSnapshot> ExecuteAsync(bool start, bool stop, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (stop) await StopHostAsync();
            if (!start || _app != null) return Snapshot;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _shutdown.Token);
            return await StartHostAsync(linked.Token);
        }
        finally { _gate.Release(); }
    }

    private void ApplyLanguage(ConsoleSettings settings) => Language.SetLanguage(settings.Language);

    private async Task<bool> RegisterHistoryAsync(WebApplicationBuilder builder, ApplicationPaths paths, CancellationToken token)
    {
        if (_settings == null)
        {
            _settings = new ConsoleSettingsService(builder.Environment, NullLogger<ConsoleSettingsService>.Instance,
                Language, paths);
            _settings.SettingsChanged += ApplyLanguage;
            Metrics = new MetricsCollector(_settings);
            History = new LogBuffer(_settings);
        }
        if (_settings.SettingsPath != paths.SettingsPath)
            throw new InvalidOperationException("The data directory cannot change during a server lifetime.");
        var loaded = await _settings.LoadAsync(token);
        ApplyLanguage(_settings.Current);
        if (!loaded) return false;
        builder.Services.AddSingleton(Language);
        builder.Services.AddSingleton(_settings);
        builder.Services.AddSingleton(Metrics!);
        builder.Services.AddSingleton(History!);
        return true;
    }

    private AdapterProfile[] ReadProfiles(ApplicationPaths paths)
    {
        var profiles = AdapterProfiles.Load(paths);
        foreach (var profile in profiles)
        {
            var previous = _previous.FirstOrDefault(p => p.Settings.Identity == profile.Settings.Identity &&
                p.Settings.UpstreamBaseUrl == profile.Settings.UpstreamBaseUrl);
            if (previous == null) continue;
            for (var i = 0; i < profile.Keys.Length; i++)
                profile.Keys[i] = previous.Keys.FirstOrDefault(k => k.Secret == profile.Keys[i].Secret) ?? profile.Keys[i];
        }
        return profiles;
    }

    private async Task<ServerSnapshot> StartHostAsync(CancellationToken token)
    {
        Publish(ServerState.Starting);
        WebApplicationBuilder? builder = null;
        WebApplication? candidate = null;
        ImmutableArray<string> addresses = [];
        var starting = false;
        try
        {
            token.ThrowIfCancellationRequested();
            builder = createBuilder();
            // A configuration reload must never redirect writes outside the application's lease.
            var paths = dataPaths ?? builder.GetDataPaths();
            if (!await RegisterHistoryAsync(builder, paths, token))
                return Publish(ServerState.Error, error: "Server.SettingsFailed");
            builder.Services.AddAdapterCore(paths);
            var profiles = ReadProfiles(paths);
            builder.AddAdapterServer(profiles);
            configureServices?.Invoke(builder.Services);
            candidate = builder.Build();
            var url = builder.Configuration["OpenCodeAdapter:ListenUrl"] ?? OpenCodeAdapterOptions.DefaultListenUrl;
            if (!candidate.CheckReadiness())
            {
                Publish(ServerState.SetupRequired);
                if (setup == null || !await setup(candidate.Services, url, token) || !candidate.CheckReadiness())
                    return Snapshot;
                Publish(ServerState.Starting);
            }

            token.ThrowIfCancellationRequested();
            candidate.ConfigureStartup();
            candidate.MapAdapter();
            addresses = profiles.Length == 0 ? [url.TrimEnd('/') + "/v1"] :
                [.. profiles.Where(p => p.Settings.Enabled).Select(p => p.Settings.Url)];
            starting = true;
            await candidate.StartAsync(token);
            token.ThrowIfCancellationRequested();
            _previous = profiles;
            _app = candidate;
            candidate = null;
            return Publish(ServerState.Running, addresses);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Publish(ServerState.Stopped);
            throw;
        }
        catch (Exception ex)
        {
            // Only return known loopback authorities. Framework messages may contain sensitive input.
            var failed = addresses.Select(a => new Uri(a).GetLeftPart(UriPartial.Authority))
                .FirstOrDefault(a => ex.Message.Contains(a + ":", StringComparison.OrdinalIgnoreCase)
                    || ex.Message.EndsWith(a, StringComparison.OrdinalIgnoreCase));
            return Publish(ServerState.Error, error: failed == null ? "Server.StartFailed" : "Server.BindFailed",
                failedAddress: failed);
        }
        finally
        {
            if (candidate != null) await ReleaseAsync(candidate, starting);
            else if (_app == null && builder != null) ((IDisposable)builder.Configuration).Dispose();
        }
    }

    private static async Task ReleaseAsync(WebApplication app, bool started)
    {
        try
        {
            if (started) await app.StopAsync(CancellationToken.None);
        }
        finally { await app.DisposeAsync(); }
    }

    private async Task StopHostAsync()
    {
        var app = Interlocked.Exchange(ref _app, null);
        if (app != null)
        {
            Publish(ServerState.Stopping, Snapshot.Addresses);
            await ReleaseAsync(app, true);
        }
        Publish(ServerState.Stopped);
    }

    public ValueTask DisposeAsync()
    {
        lock (_shutdown) return new ValueTask(_disposal ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        await _shutdown.CancelAsync();
        await _gate.WaitAsync();
        try
        {
            if (_disposed) return;
            _disposed = true;
            try { await StopHostAsync(); }
            finally
            {
                if (_settings != null) _settings.SettingsChanged -= ApplyLanguage;
                Metrics?.Dispose();
                History?.Dispose();
                _settings?.Dispose();
                _previous = [];
                _shutdown.Dispose();
            }
        }
        finally { _gate.Release(); }
    }
}
