using OpenCodeGoAdapter.Configuration.Enum;
using System.ComponentModel.DataAnnotations;

namespace OpenCodeGoAdapter.Configuration;

/// <summary>
/// Параметры, общие для всех интерфейсов.
/// </summary>
public record SharedSettings
{
    public SharedSettings SharedCopy() => new(this);

    /// <summary>
    /// Версия схемы файла настроек.
    /// </summary>
    [Range(2, 2)]
    public int SchemaVersion { get; init; } = 2;

    [System.Text.Json.Serialization.JsonConverter(typeof(RouteModeConverter))]
    public RouteMode PrimaryRouteMode { get; init; } = RouteMode.Direct;

    /// <summary>
    /// Язык пользовательского интерфейса.
    /// </summary>
    [Required]
    [RegularExpression(
        "^(ru|en)$",
        ErrorMessage = "Supported languages: ru, en.")]
    public string Language { get; init; } = "ru";

    /// <summary>
    /// Режим детализации логирования.
    /// </summary>
    [EnumDataType(typeof(LogModeEnum))]
    public LogModeEnum LogMode { get; init; } =
        LogModeEnum.Normal;

    /// <summary>
    /// Максимальное количество событий в журнале.
    /// </summary>
    [Range(10, 10000)]
    public int MaxLogEntries { get; init; } = 100;

    /// <summary>
    /// Максимальное количество запросов в истории.
    /// </summary>
    [Range(10, 10000)]
    public int MaxRequestHistory { get; init; } = 100;

    /// <summary>
    /// Максимальное количество сессий,
    /// для которых хранится подробная статистика.
    /// </summary>
    [Range(10, 10000)]
    public int MaxSessionHistory { get; init; } = 500;

    /// <summary>
    /// Настройки метрик.
    /// </summary>
    [Required]
    public MetricsOptions Metrics { get; init; } = new();

    /// <summary>
    /// Настройки диагностики.
    /// </summary>
    [Required]
    public DiagnosticsOptions Diagnostics { get; init; } = new();
}
