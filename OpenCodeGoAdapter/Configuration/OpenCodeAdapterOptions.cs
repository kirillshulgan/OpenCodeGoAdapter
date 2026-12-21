using System.ComponentModel.DataAnnotations;

namespace OpenCodeGoAdapter.Configuration;

/// <summary>
/// Основные настройки HTTP-адаптера.
/// </summary>
public sealed class OpenCodeAdapterOptions
{
    public const string SectionName = "OpenCodeAdapter";

    /// <summary>
    /// Адрес локального HTTP-сервера.
    /// </summary>
    [Required]
    public string ListenUrl { get; set; } =
        "http://127.0.0.1:5150";

    /// <summary>
    /// API-ключ локального адаптера.
    /// Используется для авторизации Visual Studio.
    /// </summary>
    [Required(ErrorMessage = "AdapterKey must be specified.")]
    public string AdapterKey { get; set; } =
        string.Empty;

    /// <summary>
    /// API-ключ OpenCode Go.
    /// </summary>
    [Required(ErrorMessage = "UpstreamApiKey must be specified.")]
    public string UpstreamApiKey { get; set; } =
        string.Empty;

    /// <summary>
    /// Базовый адрес API OpenCode Go.
    /// </summary>
    [Required]
    public string UpstreamBaseUrl { get; set; } =
        "https://opencode.ai/zen/go/v1/";

    /// <summary>
    /// Максимальная продолжительность запроса в минутах.
    /// </summary>
    [Range(1, 180)]
    public int RequestTimeoutMinutes { get; set; } = 30;

    /// <summary>
    /// Максимальное время установки соединения в секундах.
    /// </summary>
    [Range(1, 300)]
    public int ConnectTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// Время жизни соединения в пуле HTTP-соединений.
    /// </summary>
    [Range(1, 1440)]
    public int PooledConnectionLifetimeMinutes { get; set; } = 10;

    /// <summary>
    /// Размер буфера потоковой передачи данных в байтах.
    /// </summary>
    [Range(1024, 1048576)]
    public int StreamBufferSize { get; set; } = 8192;

    /// <summary>
    /// Максимальный размер одного анализируемого SSE-события.
    /// </summary>
    [Range(4096, 16777216)]
    public int MaxSseEventSize { get; set; } = 1048576;

    /// <summary>
    /// Проверяет корректность локального адреса.
    /// </summary>
    public static bool IsValidListenUrl(string value)
    {
        return Uri.TryCreate(
                   value,
                   UriKind.Absolute,
                   out var uri)
               && uri.Scheme == Uri.UriSchemeHttp
               && uri.IsLoopback
               && uri.Port > 0
               && string.IsNullOrEmpty(uri.UserInfo)
               && string.IsNullOrEmpty(uri.Query)
               && string.IsNullOrEmpty(uri.Fragment)
               && uri.AbsolutePath == "/";
    }

    /// <summary>
    /// Проверяет корректность адреса внешнего API.
    /// </summary>
    public static bool IsValidUpstreamUrl(string value)
    {
        return Uri.TryCreate(
                   value,
                   UriKind.Absolute,
                   out var uri)
               && uri.Scheme == Uri.UriSchemeHttps
               && !string.IsNullOrWhiteSpace(uri.Host)
               && string.IsNullOrEmpty(uri.UserInfo)
               && string.IsNullOrEmpty(uri.Query)
               && string.IsNullOrEmpty(uri.Fragment)
               && uri.AbsolutePath.EndsWith("/", StringComparison.Ordinal);
    }
}