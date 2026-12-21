namespace OpenCodeGoAdapter.Configuration;

/// <summary>
/// Дополнительные диагностические настройки.
/// </summary>
public sealed record DiagnosticsOptions
{
    /// <summary>
    /// Отображать успешные запросы получения списка моделей.
    /// </summary>
    public bool ShowModelRequests { get; init; } = false;

    /// <summary>
    /// Отображать успешные проверки состояния сервиса.
    /// </summary>
    public bool ShowHealthChecks { get; init; } = false;

    /// <summary>
    /// Отображать идентификатор взаимодействия Visual Studio.
    /// </summary>
    public bool ShowInteractionId { get; init; } = false;

    /// <summary>
    /// Отображать полный идентификатор сессии
    /// вместо первых восьми символов.
    /// </summary>
    public bool ShowFullSessionId { get; init; } = false;

    /// <summary>
    /// Отображать размер полученного ответа.
    /// </summary>
    public bool ShowResponseSize { get; init; } = false;

    /// <summary>
    /// Отображать HTTP-метод и маршрут запроса.
    /// </summary>
    public bool ShowRequestPath { get; init; } = false;

    /// <summary>
    /// Отображать время получения HTTP-заголовков.
    /// </summary>
    public bool ShowResponseHeadersTime { get; init; } = false;

    /// <summary>
    /// Отображать алгоритм определения сессии.
    /// </summary>
    public bool ShowSessionResolutionMethod { get; init; } = false;
}