namespace OpenCodeGoAdapter.Logging;

/// <summary>
/// Неизменяемый снимок данных HTTP-запроса
/// для отображения в журнале.
/// </summary>
public sealed record RequestLogData
{
    public Configuration.RouteMode? Route { get; init; }

    /// <summary>
    /// Идентификатор сессии диалога.
    /// </summary>
    public string? SessionId { get; init; }

    /// <summary>
    /// Идентификатор взаимодействия Visual Studio.
    /// </summary>
    public string? InteractionId { get; init; }

    /// <summary>
    /// Наименование используемой модели.
    /// </summary>
    public string? Model { get; init; }

    /// <summary>
    /// Инициатор запроса: user, agent или other.
    /// </summary>
    public string? Initiator { get; init; }

    /// <summary>
    /// HTTP-метод.
    /// </summary>
    public string Method { get; init; } = "POST";

    /// <summary>
    /// Маршрут запроса без query string.
    /// </summary>
    public string Endpoint { get; init; } =
        "/v1/chat/completions";

    /// <summary>
    /// HTTP-статус ответа.
    /// </summary>
    public int? StatusCode { get; init; }

    /// <summary>
    /// Признак потокового ответа.
    /// </summary>
    public bool IsStreaming { get; init; }

    /// <summary>
    /// Полная продолжительность запроса.
    /// </summary>
    public double? DurationSeconds { get; init; }

    /// <summary>
    /// Время до первого содержательного фрагмента ответа.
    /// </summary>
    public double? TTFTSeconds { get; init; }

    /// <summary>
    /// Время получения HTTP-заголовков.
    /// </summary>
    public long? ResponseHeadersMilliseconds { get; init; }

    /// <summary>
    /// Количество входящих токенов.
    /// </summary>
    public long? InputTokens { get; init; }

    /// <summary>
    /// Количество исходящих токенов.
    /// </summary>
    public long? OutputTokens { get; init; }

    /// <summary>
    /// Количество кешированных токенов.
    /// </summary>
    public long? CachedTokens { get; init; }

    /// <summary>
    /// Скорость генерации.
    /// </summary>
    public double? TokensPerSecond { get; init; }

    /// <summary>
    /// Количество вызовов инструментов.
    /// </summary>
    public int? ToolCalls { get; init; }

    /// <summary>
    /// Размер полученного ответа в байтах.
    /// </summary>
    public long? ResponseBytes { get; init; }

    /// <summary>
    /// Алгоритм определения сессии.
    /// </summary>
    public string? SessionResolutionMethod { get; init; }

    /// <summary>
    /// Запрос отменён клиентом.
    /// </summary>
    public bool IsCancelled { get; init; }

    /// <summary>
    /// Превышено время ожидания.
    /// </summary>
    public bool IsTimedOut { get; init; }

    /// <summary>
    /// Передача уже начатого ответа была прервана.
    /// </summary>
    public bool IsStreamAborted { get; init; }

    /// <summary>
    /// Тип исключения без текста исключения.
    /// </summary>
    public string? ErrorType { get; init; }

    /// <summary>
    /// Запрос списка моделей.
    /// </summary>
    public bool IsModelRequest =>
        Endpoint.EndsWith("/models", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Проверка состояния приложения.
    /// </summary>
    public bool IsHealthCheck =>
        Endpoint == "/health";

    /// <summary>
    /// Успешное завершение запроса.
    /// </summary>
    public bool IsSuccessful =>
        StatusCode is >= 200 and < 300
        && !IsCancelled
        && !IsTimedOut
        && !IsStreamAborted
        && ErrorType is null;
}
