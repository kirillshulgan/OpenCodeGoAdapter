using System.Text.Json.Serialization;

namespace OpenCodeGoAdapter.Configuration;

/// <summary>
/// Настройки отображения и сбора метрик.
/// </summary>
public sealed record MetricsOptions
{
    /// <summary>
    /// Используемая модель искусственного интеллекта.
    /// </summary>
    public bool Model { get; init; } = true;

    /// <summary>
    /// Time To First Token.
    /// </summary>
    public bool TTFT { get; init; } = true;

    /// <summary>
    /// Полное время выполнения запроса.
    /// </summary>
    public bool Duration { get; init; } = true;

    /// <summary>
    /// Количество входящих токенов.
    /// </summary>
    public bool InputTokens { get; init; } = true;

    /// <summary>
    /// Количество исходящих токенов.
    /// </summary>
    public bool OutputTokens { get; init; } = true;

    /// <summary>
    /// Количество кешированных входящих токенов.
    /// </summary>
    public bool CachedTokens { get; init; } = false;

    /// <summary>
    /// Скорость генерации токенов.
    /// </summary>
    public bool TokensPerSecond { get; init; } = true;

    /// <summary>
    /// Количество вызовов инструментов.
    /// </summary>
    public bool ToolCalls { get; init; } = false;

    /// <summary>
    /// Идентификатор сессии диалога.
    /// </summary>
    public bool SessionId { get; init; } = true;

    /// <summary>
    /// Инициатор запроса.
    /// </summary>
    public bool Initiator { get; init; } = true;

    /// <summary>
    /// Требуется ли получение статистики использования токенов.
    /// </summary>
    [JsonIgnore]
    public bool RequiresUsageInspection =>
        InputTokens ||
        OutputTokens ||
        CachedTokens ||
        TokensPerSecond;

    /// <summary>
    /// Требуется ли анализ времени получения токенов.
    /// </summary>
    [JsonIgnore]
    public bool RequiresTokenTiming =>
        TTFT ||
        TokensPerSecond;

    /// <summary>
    /// Требуется ли анализ содержимого ответа.
    /// </summary>
    [JsonIgnore]
    public bool RequiresResponseInspection =>
        RequiresUsageInspection ||
        RequiresTokenTiming ||
        ToolCalls;
}