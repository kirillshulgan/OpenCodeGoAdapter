using Microsoft.AspNetCore.Razor.TagHelpers;
using OpenCodeGoAdapter.Configuration.Enum;

namespace OpenCodeGoAdapter.Configuration;

/// <summary>
/// Методы расширения для режимов логирования.
/// </summary>
public static class LogModeExtensions
{
    /// <summary>
    /// Возвращает минимальный уровень логирования.
    /// </summary>
    public static LogLevel GetMinimumLevel(
        this LogModeEnum mode)
    {
        return mode switch
        {
            LogModeEnum.Normal => LogLevel.Information,

            LogModeEnum.Quiet => LogLevel.Warning,

            LogModeEnum.Silent => LogLevel.Error,

            LogModeEnum.Debug => LogLevel.Debug,

            _ => LogLevel.Information
        };
    }

    /// <summary>
    /// Определяет, должно ли событие отображаться
    /// при текущем режиме логирования.
    /// </summary>
    public static bool IsEnabled(
        this LogModeEnum mode,
        LogLevel level)
    {
        return level >= mode.GetMinimumLevel()
               && level < LogLevel.None;
    }
}