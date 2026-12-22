using OpenCodeGoAdapter.Localization;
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

    /// <summary>
    /// Событие успешного изменения настроек.
    /// </summary>
    public event Action<ConsoleSettings>? SettingsChanged;

    /// <summary>
    /// Загружает настройки.
    /// Если файл отсутствует, создаёт его.
    /// </summary>
    public async Task LoadAsync(
        CancellationToken cancellationToken = default)
    {
        ConsoleSettings? loadedSettings = null;

        await _fileLock.WaitAsync(cancellationToken);

        try
        {
            var source = File.Exists(_settingsPath) ? _settingsPath : _legacyPath;
            if (!File.Exists(source))
            {
                loadedSettings =
                    ConsoleSettings.CreateDefault();

                await WriteFileAsync(
                    loadedSettings,
                    cancellationToken);
            }
            else
            {
                await using var stream = new FileStream(
                    source,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    bufferSize: 4096,
                    useAsync: true);

                loadedSettings =
                    await JsonSerializer.DeserializeAsync<
                        ConsoleSettings>(
                            stream,
                            JsonOptions,
                            cancellationToken);

                if (loadedSettings is null)
                {
                    throw new JsonException(
                        "Console settings cannot be null.");
                }

                Validate(loadedSettings);
                if (source != _settingsPath)
                    await WriteFileAsync(loadedSettings, cancellationToken);
            }

            Volatile.Write(
                ref _current,
                loadedSettings);
        }
        catch (JsonException)
        {
            _logger.LogWarning(
                "{Message}",
                _localization["Configuration.InvalidJson"]);

            return;
        }
        catch (ValidationException ex)
        {
            _logger.LogWarning(
                "{Message}",
                _localization.Format(
                    "Configuration.ValidationFailed",
                    ex.Message));

            return;
        }
        catch (IOException ex)
        {
            _logger.LogWarning(
                "{Message}",
                _localization.Format(
                    "Configuration.ReadFailed",
                    ex.GetType().Name));

            return;
        }
        catch (UnauthorizedAccessException)
        {
            _logger.LogWarning(
                "{Message}",
                _localization["Configuration.AccessDenied"]);

            return;
        }
        finally
        {
            _fileLock.Release();
        }

        NotifySettingsChanged();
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

        Validate(settings);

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
            ConsoleSettings.CreateDefault(),
            cancellationToken);
    }

    /// <summary>
    /// Проверяет корректность настроек.
    /// </summary>
    private static void Validate(
        ConsoleSettings settings)
    {
        Validator.ValidateObject(
            settings,
            new ValidationContext(settings),
            validateAllProperties: true);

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
    private async Task WriteFileAsync(
        ConsoleSettings settings,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(
            _settingsPath);

        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temporaryPath =
            $"{_settingsPath}.{Guid.NewGuid():N}.tmp";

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
                await JsonSerializer.SerializeAsync(
                    stream,
                    settings,
                    JsonOptions,
                    cancellationToken);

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
                    File.Move(temporaryPath, _settingsPath, overwrite: true);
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
