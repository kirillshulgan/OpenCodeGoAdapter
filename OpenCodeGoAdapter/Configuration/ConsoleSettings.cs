using Microsoft.AspNetCore.Razor.TagHelpers;
using OpenCodeGoAdapter.Configuration.Enum;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace OpenCodeGoAdapter.Configuration;

/// <summary>
/// Пользовательские настройки консольного интерфейса.
/// </summary>
public sealed record ConsoleSettings
{
    /// <summary>
    /// Версия схемы файла настроек.
    /// </summary>
    [Range(1, 1)]
    public int SchemaVersion { get; init; } = 1;

    /// <summary>
    /// Язык пользовательского интерфейса.
    /// </summary>
    [Required]
    [RegularExpression(
        "^(ru|en)$",
        ErrorMessage = "Supported languages: ru, en.")]
    public string Language { get; init; } = "ru";

    /// <summary>
    /// Режим отображения консоли.
    /// </summary>
    [EnumDataType(typeof(DisplayModeEnum))]
    public DisplayModeEnum DisplayMode { get; init; } =
        DisplayModeEnum.Dashboard;

    /// <summary>
    /// Режим детализации логирования.
    /// </summary>
    [EnumDataType(typeof(LogModeEnum))]
    public LogModeEnum LogMode { get; init; } =
        LogModeEnum.Normal;

    /// <summary>
    /// Использовать цветное оформление.
    /// </summary>
    public bool UseColors { get; init; } = true;

    /// <summary>
    /// Интервал обновления Dashboard в миллисекундах.
    /// </summary>
    [Range(100, 5000)]
    public int RefreshIntervalMs { get; init; } = 500;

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
    /// Формат отображения времени.
    /// </summary>
    [Required]
    [RegularExpression(
        "^(HH:mm:ss|HH:mm:ss\\.fff|yyyy-MM-dd HH:mm:ss)$")]
    public string TimestampFormat { get; init; } =
        "HH:mm:ss";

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

    /// <summary>
    /// Создаёт настройки по умолчанию.
    /// </summary>
    public static ConsoleSettings CreateDefault()
    {
        return new ConsoleSettings();
    }
}