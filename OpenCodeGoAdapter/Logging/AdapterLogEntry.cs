using System.Collections.Immutable;

namespace OpenCodeGoAdapter.Logging;

/// <summary>
/// Неизменяемая запись журнала приложения.
/// </summary>
public sealed record AdapterLogEntry
{
    /// <summary>
    /// Уникальный последовательный номер записи.
    /// </summary>
    public long SequenceId { get; init; }

    /// <summary>
    /// Время формирования события.
    /// </summary>
    public DateTimeOffset Timestamp { get; init; } =
        DateTimeOffset.Now;

    /// <summary>
    /// Уровень логирования.
    /// </summary>
    public LogLevel Level { get; init; } =
        LogLevel.Information;

    /// <summary>
    /// Ключ локализации сообщения.
    /// </summary>
    public string? MessageKey { get; init; }

    /// <summary>
    /// Аргументы форматированного сообщения.
    /// </summary>
    public ImmutableArray<object?> Arguments { get; init; } =
        ImmutableArray<object?>.Empty;

    /// <summary>
    /// Данные HTTP-запроса.
    /// </summary>
    public RequestLogData? Request { get; init; }

    /// <summary>
    /// Идентификатор сессии для обычного события.
    /// </summary>
    public string? SessionId { get; init; }

    /// <summary>
    /// Является ли событие записью HTTP-запроса.
    /// </summary>
    public bool IsRequest => Request is not null;
}