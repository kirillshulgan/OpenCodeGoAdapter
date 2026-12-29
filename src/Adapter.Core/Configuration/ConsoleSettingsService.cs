using OpenCodeGoAdapter.Localization;
using OpenCodeGoAdapter.Credentials;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenCodeGoAdapter.Configuration;

/// <summary>
/// Управляет пользовательскими настройками консоли.
/// </summary>
public sealed class ConsoleSettingsService : IDisposable
{
    private const string FileName = "consolesettings.json";

    private readonly string _settingsPath;
    private readonly string _legacyPath;

    private readonly SemaphoreSlim _fileLock = new(1, 1);

    private readonly LocalizationService _localization;

    private readonly ILogger<ConsoleSettingsService> _logger;


    private ConsoleSettings _current =
        ConsoleSettings.CreateDefault();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,

        PropertyNameCaseInsensitive = true,
        AllowDuplicateProperties = false,

        ReadCommentHandling = JsonCommentHandling.Skip,

        AllowTrailingCommas = true,

        Converters =
        {
            new JsonStringEnumConverter(
                namingPolicy: null,
                allowIntegerValues: false)
        }
    };

    public ConsoleSettingsService(
        IHostEnvironment environment,
        ILogger<ConsoleSettingsService> logger,
        LocalizationService localization,
        ApplicationPaths? paths = null)
    {
        _logger = logger;

        _localization = localization;

        _legacyPath = Path.Combine(environment.ContentRootPath, FileName);
        _settingsPath = paths?.SettingsPath ?? _legacyPath;
    }

    /// <summary>
    /// Текущий неизменяемый снимок настроек.
    /// </summary>
    public ConsoleSettings Current =>
        Volatile.Read(ref _current);

    /// <summary>
    /// Полный путь к файлу настроек.
    /// </summary>
    public string SettingsPath => _settingsPath;
    public string SharedPath => Path.Combine(Path.GetDirectoryName(_settingsPath)!, "settings.json");
    public string BackupPath => _settingsPath + ".0.0.2.bak";
    private string JournalPath => SharedPath + ".rollback";

    public SharedSettings Shared => Current.SharedCopy();

    /// <summary>Updates common preferences without replacing the CLI appearance file.</summary>
    public Task SaveSharedAsync(SharedSettings shared, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(shared);
        return UpdateSharedAsync(_ => shared, cancellationToken);
    }

    public Task SetPrimaryRouteModeAsync(RouteMode mode, CancellationToken cancellationToken = default) =>
        UpdateSharedAsync(current => current with { PrimaryRouteMode = mode }, cancellationToken);

    // Commit the route first: credentials that would let the next start bypass setup must never
    // become usable with the previous route. Publish only after the atomic credential write.
    public async Task<OperationResult> SaveSetupAsync(RouteMode mode, CredentialService credentials,
        CredentialSettings draft, CancellationToken cancellationToken)
    {
        await _fileLock.WaitAsync(cancellationToken);
        try
        {
            await RecoverAsync();
            cancellationToken.ThrowIfCancellationRequested();
            if (mode == Current.PrimaryRouteMode && mode is RouteMode.Direct or RouteMode.AdapterHost)
                return credentials.TrySave(draft);
            var next = Current with { PrimaryRouteMode = mode };
            Validate(next, forWrite: true);
            var previous = await File.ReadAllBytesAsync(SharedPath, cancellationToken);
            await ReplaceAsync(SharedPath, JsonSerializer.SerializeToUtf8Bytes<SharedSettings>(next, JsonOptions),
                cancellationToken);
            var committed = false;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = credentials.TrySave(draft);
                if (!result.Succeeded) return result;
                committed = true;
                Volatile.Write(ref _current, next);
            }
            finally
            {
                if (!committed) await RestoreAsync(SharedPath, previous);
            }
        }
        finally { _fileLock.Release(); }
        NotifySettingsChanged();
        return new OperationResult(OperationStatus.Saved);
    }

    private async Task UpdateSharedAsync(Func<SharedSettings, SharedSettings> change, CancellationToken cancellationToken)
    {
        await _fileLock.WaitAsync(cancellationToken);
        try
        {
            await RecoverAsync();
            var next = new ConsoleSettings(change(Shared), Current.Appearance());
            Validate(next, forWrite: true);
            if (!File.Exists(SharedPath))
                throw new InvalidOperationException("Load settings before updating shared preferences.");
            await ReplaceAsync(SharedPath, JsonSerializer.SerializeToUtf8Bytes<SharedSettings>(next, JsonOptions),
                cancellationToken);
            Volatile.Write(ref _current, next);
        }
        finally { _fileLock.Release(); }
        NotifySettingsChanged();
    }

    /// <summary>
    /// Событие успешного изменения настроек.
    /// </summary>
    public event Action<ConsoleSettings>? SettingsChanged;

    private static ConsoleSettings ReadSettings(JsonElement json)
    {
        var value = json.Deserialize<ConsoleSettings>(JsonOptions) ?? throw new JsonException();
        bool Has(string name) => json.EnumerateObject().Any(p =>
            p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        var version = Has(nameof(SharedSettings.SchemaVersion)) ? value.SchemaVersion : 1;
        if (version is not (1 or 2)) throw new JsonException("Unsupported settings schema.");
        return value with
        {
            SchemaVersion = 2,
            PrimaryRouteMode = Has(nameof(SharedSettings.PrimaryRouteMode)) ? value.PrimaryRouteMode :
                version == 1 ? RouteMode.Direct : RouteMode.Invalid
        };
    }

    /// <summary>
    /// Загружает настройки.
    /// Если файл отсутствует, создаёт его.
    /// </summary>
    public async Task<bool> LoadAsync(
        CancellationToken cancellationToken = default)
    {
        ConsoleSettings? loadedSettings = null;

        await _fileLock.WaitAsync(cancellationToken);

        try
        {
            await RecoverAsync();
            var hasProfile = File.Exists(_settingsPath);
            var hasShared = File.Exists(SharedPath);
            var source = hasProfile ? _settingsPath : _legacyPath;
            await using (Stream stream = File.Exists(source)
                ? File.OpenRead(source)
                : typeof(ConsoleSettingsService).Assembly.GetManifestResourceStream(FileName)
                    ?? throw new InvalidOperationException($"Missing resource: {FileName}"))
            {
                loadedSettings = ReadSettings(await JsonSerializer.DeserializeAsync<JsonElement>(
                    stream, JsonOptions, cancellationToken));
            }

            if (hasShared)
            {
                var shared = ReadSettings(JsonSerializer.Deserialize<JsonElement>(
                    await File.ReadAllBytesAsync(SharedPath, cancellationToken), JsonOptions));
                loadedSettings = new ConsoleSettings(shared, loadedSettings.Appearance());
            }
            Validate(loadedSettings);
            if (!hasShared)
                await WriteFileAsync(loadedSettings, cancellationToken);
            else if (!hasProfile)
                await ReplaceAsync(_settingsPath, JsonSerializer.SerializeToUtf8Bytes(loadedSettings.Appearance(), JsonOptions),
                    cancellationToken);
            Volatile.Write(
                ref _current,
                loadedSettings);
        }
        catch (JsonException)
        {
            _logger.LogWarning(
                "{Message}",
                _localization["Configuration.InvalidJson"]);

            return false;
        }
        catch (ValidationException ex)
        {
            _logger.LogWarning(
                "{Message}",
                _localization.Format(
                    "Configuration.ValidationFailed",
                    ex.Message));

            return false;
        }
        catch (IOException ex)
        {
            _logger.LogWarning(
                "{Message}",
                _localization.Format(
                    "Configuration.ReadFailed",
                    ex.GetType().Name));

            return false;
        }
        catch (UnauthorizedAccessException)
        {
            _logger.LogWarning(
                "{Message}",
                _localization["Configuration.AccessDenied"]);

            return false;
        }
        finally
        {
            _fileLock.Release();
        }

        NotifySettingsChanged();
        return true;
    }

    /// <summary>
    /// Сохраняет новые настройки и применяет их
    /// без перезапуска приложения.
    /// </summary>
    public async Task SaveAsync(
        ConsoleSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        Validate(settings, forWrite: true);

        await _fileLock.WaitAsync(cancellationToken);

        try
        {
            await WriteFileAsync(
                settings,
                cancellationToken);

            Volatile.Write(
                ref _current,
                settings);
        }
        finally
        {
            _fileLock.Release();
        }

        NotifySettingsChanged();
    }

    /// <summary>
    /// Повторно загружает настройки с диска.
    /// </summary>
    public Task ReloadAsync(
        CancellationToken cancellationToken = default)
    {
        return LoadAsync(cancellationToken);
    }

    /// <summary>
    /// Восстанавливает настройки по умолчанию.
    /// </summary>
    public Task ResetAsync(
        CancellationToken cancellationToken = default)
    {
        return SaveAsync(
            ConsoleSettings.CreateDefault() with { PrimaryRouteMode = Current.PrimaryRouteMode },
            cancellationToken);
    }

    /// <summary>
    /// Проверяет корректность настроек.
    /// </summary>
    private static void Validate(ConsoleSettings settings, bool forWrite = false)
    {
        if (forWrite && settings.PrimaryRouteMode is not (RouteMode.Direct or RouteMode.AdapterHost))
            throw new InvalidOperationException("Correct the primary route before saving settings.");

        Validator.ValidateObject(
            settings,
            new ValidationContext(settings),
            validateAllProperties: true);

        if (settings.Diagnostics is null || settings.Metrics is null)
            throw new ValidationException("Metrics and diagnostics are required.");
        var appearance = settings.Appearance();
        Validator.ValidateObject(appearance, new ValidationContext(appearance), true);

        Validator.ValidateObject(
            settings.Metrics,
            new ValidationContext(settings.Metrics),
            validateAllProperties: true);

        Validator.ValidateObject(
            settings.Diagnostics,
            new ValidationContext(settings.Diagnostics),
            validateAllProperties: true);
    }

    /// <summary>
    /// Сохраняет настройки через временный файл.
    /// </summary>
    private sealed record PreviousFiles([property: JsonRequired] byte[]? Console, [property: JsonRequired] byte[]? Shared);

    private async Task WriteFileAsync(ConsoleSettings settings, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
        await RecoverAsync();
        var previous = new PreviousFiles(
            File.Exists(_settingsPath) ? await File.ReadAllBytesAsync(_settingsPath, cancellationToken) : null,
            File.Exists(SharedPath) ? await File.ReadAllBytesAsync(SharedPath, cancellationToken) : null);
        if (previous is { Console: not null, Shared: null } && !File.Exists(BackupPath))
            await ReplaceAsync(BackupPath, previous.Console, cancellationToken);

        var visual = JsonSerializer.SerializeToUtf8Bytes(settings.Appearance(), JsonOptions);
        var shared = JsonSerializer.SerializeToUtf8Bytes<SharedSettings>(settings, JsonOptions);
        await ReplaceAsync(JournalPath, JsonSerializer.SerializeToUtf8Bytes(previous), cancellationToken);
        try
        {
            await ReplaceAsync(_settingsPath, visual, cancellationToken);
            await ReplaceAsync(SharedPath, shared, cancellationToken);
            File.Delete(JournalPath);
        }
        catch
        {
            await RecoverAsync();
            throw;
        }
    }

    private async Task RecoverAsync()
    {
        if (!File.Exists(JournalPath)) return;
        var previous = JsonSerializer.Deserialize<PreviousFiles>(await File.ReadAllBytesAsync(JournalPath))
            ?? throw new JsonException();
        await RestoreAsync(_settingsPath, previous.Console);
        await RestoreAsync(SharedPath, previous.Shared);
        File.Delete(JournalPath);
    }

    private static async Task RestoreAsync(string path, byte[]? previous)
    {
        if (previous is null)
        {
            File.Delete(path);
            return;
        }
        if (File.Exists(path) && (await File.ReadAllBytesAsync(path)).SequenceEqual(previous)) return;
        await ReplaceAsync(path, previous, CancellationToken.None);
    }

    private static async Task ReplaceAsync(string path, byte[] bytes, CancellationToken cancellationToken)
    {
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";

        try
        {
            await using (var stream = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                useAsync: true))
            {
                await stream.WriteAsync(bytes, cancellationToken);

                await stream.FlushAsync(
                    cancellationToken);
            }

            // A Windows reader may briefly prevent replacement. Keep the old
            // file intact and retry only access denied and sharing violations.
            for (var attempt = 0; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    File.Move(temporaryPath, path, overwrite: true);
                    break;
                }
                catch (Exception ex) when (OperatingSystem.IsWindows() && attempt < 5 &&
                    (ex is UnauthorizedAccessException || ex is IOException { HResult: unchecked((int)0x80070020) }))
                {
                    await Task.Delay(10 << attempt, cancellationToken);
                }
            }
        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (IOException)
            {
                // Не подменяем исходное исключение
                // ошибкой очистки временного файла.
            }
            catch (UnauthorizedAccessException)
            {
                // Временный файл можно удалить позднее.
            }
        }
    }

    /// <summary>
    /// Уведомляет подписчиков об изменении настроек.
    /// </summary>
    private void NotifySettingsChanged()
    {
        var handlers = SettingsChanged;

        if (handlers is null)
            return;

        var settings = Current;

        foreach (Action<ConsoleSettings> handler
                 in handlers.GetInvocationList())
        {
            try
            {
                handler(settings);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    "{Message}",
                    _localization.Format(
                        "Configuration.SubscriberFailed",
                        ex.GetType().Name));
            }
        }
    }

    public void Dispose()
    {
        _fileLock.Dispose();
    }
}
