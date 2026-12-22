using Microsoft.Extensions.Options;
using OpenCodeGoAdapter.UI;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Configuration.Enum;
using System.Collections.Immutable;
using System.Threading.Channels;

namespace OpenCodeGoAdapter.Logging;

/// <summary>
/// Центральный сервис логирования приложения.
/// </summary>
public sealed class AdapterLogger
{
    private const int QueueCapacity = 1024;

    private readonly ConsoleSettingsService _settingsService;

    private readonly LogBuffer _buffer;

    private readonly object _publishLock = new();

    private readonly Channel<AdapterLogEntry> _channel;

    private readonly OpenCodeAdapterOptions _options;
    private readonly ConsoleUiState _uiState;

    private long _sequence;

    private long _droppedEntries;

    public AdapterLogger(
        ConsoleSettingsService settingsService,
        LogBuffer buffer,
        ConsoleUiState uiState,
        IOptions<OpenCodeAdapterOptions> options)
    {
        _settingsService = settingsService;
        _buffer = buffer;
        _uiState = uiState;
        _options = options.Value;

        _channel = Channel.CreateBounded<AdapterLogEntry>(
            new BoundedChannelOptions(QueueCapacity)
            {
                SingleReader = true,

                SingleWriter = false,

                AllowSynchronousContinuations = false,

                FullMode = BoundedChannelFullMode.Wait
            });
    }

    /// <summary>
    /// Текущий режим логирования.
    /// </summary>
    public LogModeEnum CurrentMode =>
        _settingsService.Current.LogMode;

    /// <summary>
    /// Количество сообщений, не попавших в очередь вывода.
    /// </summary>
    public long DroppedEntries =>
        Interlocked.Read(ref _droppedEntries);

    /// <summary>
    /// Очередь событий для фонового обработчика.
    /// </summary>
    internal ChannelReader<AdapterLogEntry> Reader =>
        _channel.Reader;

    /// <summary>
    /// Проверяет доступность уровня логирования.
    /// </summary>
    public bool IsEnabled(LogLevel level)
    {
        return CurrentMode.IsEnabled(level);
    }

    public void Debug(
        string messageKey,
        params object?[] arguments)
    {
        Log(
            LogLevel.Debug,
            messageKey,
            arguments);
    }

    public void Information(
        string messageKey,
        params object?[] arguments)
    {
        Log(
            LogLevel.Information,
            messageKey,
            arguments);
    }

    public void Warning(
        string messageKey,
        params object?[] arguments)
    {
        Log(
            LogLevel.Warning,
            messageKey,
            arguments);
    }

    public void Error(
        string messageKey,
        params object?[] arguments)
    {
        Log(
            LogLevel.Error,
            messageKey,
            arguments);
    }

    public void Critical(
        string messageKey,
        params object?[] arguments)
    {
        Log(
            LogLevel.Critical,
            messageKey,
            arguments);
    }

    /// <summary>
    /// Добавляет обычное локализованное сообщение.
    /// </summary>
    public void Log(
        LogLevel level,
        string messageKey,
        params object?[] arguments)
    {
        if (!IsEnabled(level))
            return;

        ArgumentException.ThrowIfNullOrWhiteSpace(
            messageKey);

        var entry = new AdapterLogEntry
        {
            Level = level,

            MessageKey = _options.ContainsSensitiveData(messageKey) ? "[redacted]" : messageKey,

            Arguments = PrepareArguments(arguments)
        };

        Publish(entry);
    }

    /// <summary>
    /// Добавляет сообщение, связанное с сессией.
    /// </summary>
    public void Session(
        LogLevel level,
        string sessionId,
        string messageKey,
        params object?[] arguments)
    {
        if (!IsEnabled(level))
            return;

        var entry = new AdapterLogEntry
        {
            Level = level,

            SessionId = Limit(sessionId, 64),

            MessageKey = _options.ContainsSensitiveData(messageKey) ? "[redacted]" : messageKey,

            Arguments = PrepareArguments(arguments)
        };

        Publish(entry);
    }

    /// <summary>
    /// Добавляет итоговую запись HTTP-запроса.
    /// </summary>
    public void Request(RequestLogData request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var settings = _settingsService.Current;

        var level = ResolveRequestLevel(request);

        if (!settings.LogMode.IsEnabled(level))
            return;

        if (request.IsSuccessful)
        {
            if (request.IsModelRequest &&
                !settings.Diagnostics.ShowModelRequests)
            {
                return;
            }

            if (request.IsHealthCheck &&
                !settings.Diagnostics.ShowHealthChecks)
            {
                return;
            }
        }

        // Не удерживаем в журнале произвольные
        // длинные строки из входящего запроса.
        var safeRequest = request with
        {
            SessionId = Limit(request.SessionId, 64),

            InteractionId = Limit(
                request.InteractionId,
                64),

            Model = Limit(request.Model, 80),

            Initiator = Limit(request.Initiator, 16),

            Method = Limit(request.Method, 10)
                     ?? string.Empty,

            Endpoint = Limit(request.Endpoint, 120)
                       ?? string.Empty,

            ErrorType = Limit(request.ErrorType, 100),

            SessionResolutionMethod = Limit(
                request.SessionResolutionMethod,
                50)
        };

        var entry = new AdapterLogEntry
        {
            Level = level,

            Request = safeRequest
        };

        Publish(entry);
    }

    /// <summary>
    /// Очищает журнал событий.
    /// </summary>
    public void Clear()
    {
        _buffer.Clear();
    }

    /// <summary>
    /// Завершает приём событий для фонового вывода.
    /// </summary>
    internal void Complete()
    {
        _channel.Writer.TryComplete();
    }

    private void Publish(AdapterLogEntry entry)
    {
        lock (_publishLock)
        {
            var publishedEntry = entry with
            {
                SequenceId = ++_sequence
            };

            _buffer.Add(publishedEntry);

            // The dashboard reads the buffer. Do not replay its events after F8.
            if (!_uiState.IsDashboardActive && !_channel.Writer.TryWrite(publishedEntry))
            {
                Interlocked.Increment(
                    ref _droppedEntries);
            }
        }
    }

    private static LogLevel ResolveRequestLevel(
        RequestLogData request)
    {
        if (request.IsCancelled)
            return LogLevel.Warning;

        if (request.IsTimedOut ||
            request.IsStreamAborted ||
            request.ErrorType is not null)
        {
            return LogLevel.Error;
        }

        return request.StatusCode switch
        {
            >= 500 => LogLevel.Error,

            >= 300 => LogLevel.Warning,

            null => LogLevel.Error,

            _ => LogLevel.Information
        };
    }

    private ImmutableArray<object?> PrepareArguments(
        object?[]? arguments)
    {
        if (arguments is null || arguments.Length == 0)
            return ImmutableArray<object?>.Empty;

        return arguments
            .Take(16)
            .Select(argument => argument switch
            {
                string text =>
                    (object?)Limit(
                        text,
                        256),

                Exception exception =>
                    exception.GetType().Name,

                null => null,

                bool or byte or sbyte or short or ushort
                    or int or uint or long or ulong
                    or float or double or decimal
                    or DateTime or DateTimeOffset
                    or TimeSpan or Guid =>
                    argument,

                _ => argument.GetType().Name
            })
            .ToImmutableArray();
    }

    private string? Limit(
        string? value,
        int maxLength)
    {
        if (value != null && _options.ContainsSensitiveData(value))
            return "[redacted]";

        return value is null
            ? null
            : RequestLogFormatter.Sanitize(
                value,
                maxLength);
    }
}
