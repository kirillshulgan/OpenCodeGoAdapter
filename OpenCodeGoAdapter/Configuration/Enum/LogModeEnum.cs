namespace OpenCodeGoAdapter.Configuration.Enum;

/// <summary>
/// Режим детализации журнала событий.
/// </summary>
public enum LogModeEnum
{
    /// <summary>
    /// Повседневная работа.
    /// Информация, предупреждения и ошибки.
    /// </summary>
    Normal = 0,

    /// <summary>
    /// Только предупреждения и ошибки.
    /// </summary>
    Quiet = 1,

    /// <summary>
    /// Только ошибки и критические события.
    /// </summary>
    Silent = 2,

    /// <summary>
    /// Расширенная диагностика приложения.
    /// </summary>
    Debug = 3
}