using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Localization;
using System.Globalization;
using System.Text;

namespace OpenCodeGoAdapter.Logging;

/// <summary>
/// Форматирует записи журнала приложения.
/// </summary>
public sealed class RequestLogFormatter
{
    private readonly LocalizationService _localization;

    public RequestLogFormatter(
        LocalizationService localization)
    {
        _localization = localization;
    }

    /// <summary>
    /// Формирует текст сообщения без времени и уровня.
    /// </summary>
    public string FormatMessage(
        AdapterLogEntry entry,
        ConsoleSettings settings)
    {
        if (entry.Request is not null)
        {
            return FormatRequest(
                entry.Request,
                settings);
        }

        if (string.IsNullOrWhiteSpace(entry.MessageKey))
            return string.Empty;

        var message = entry.Arguments.IsDefaultOrEmpty
            ? _localization[entry.MessageKey]
            : _localization.Format(
                entry.MessageKey,
                entry.Arguments.ToArray());

        message = Sanitize(message, 1024);

        if (settings.Metrics.SessionId &&
            !string.IsNullOrWhiteSpace(entry.SessionId))
        {
            var id = FormatSessionId(
                entry.SessionId,
                settings.Diagnostics.ShowFullSessionId);

            return $"[{id}] {message}";
        }

        return message;
    }

    /// <summary>
    /// Формирует полную строку журнала без ANSI-цветов.
    /// </summary>
    public string FormatLine(
        AdapterLogEntry entry,
        ConsoleSettings settings)
    {
        var timestamp = FormatTimestamp(
            entry,
            settings);

        var level = GetLevelName(entry.Level);

        var message = FormatMessage(
            entry,
            settings);

        return $"{timestamp} [{level}] {message}";
    }

    /// <summary>
    /// Формирует текст завершённого HTTP-запроса.
    /// </summary>
    private string FormatRequest(
        RequestLogData request,
        ConsoleSettings settings)
    {
        var metrics = settings.Metrics;

        var diagnostics = settings.Diagnostics;

        var parts = new List<string>(16);

        // Идентификатор сессии и инициатор.
        var prefix = new List<string>(2);

        if (metrics.SessionId &&
            !string.IsNullOrWhiteSpace(request.SessionId))
        {
            var sessionId = FormatSessionId(
                request.SessionId,
                diagnostics.ShowFullSessionId);

            prefix.Add($"[{sessionId}]");
        }

        if (metrics.Initiator &&
            !request.IsModelRequest &&
            !request.IsHealthCheck)
        {
            prefix.Add(
                FormatInitiator(request.Initiator));
        }

        if (prefix.Count > 0)
        {
            parts.Add(string.Join(" ", prefix));
        }

        // Служебные запросы.
        if (request.IsModelRequest)
        {
            parts.Add(
                _localization["Request.ModelList"]);
        }
        else if (request.IsHealthCheck)
        {
            parts.Add(
                _localization["Request.HealthCheck"]);
        }

        // Используемая модель.
        if (metrics.Model &&
            !request.IsModelRequest &&
            !request.IsHealthCheck)
        {
            parts.Add(
                string.IsNullOrWhiteSpace(request.Model)
                    ? "—"
                    : Sanitize(request.Model, 80));
        }

        if (request.Route is { } route)
            parts.Add(_localization["Route." + route]);

        // Локальный путь запроса.
        if (diagnostics.ShowRequestPath)
        {
            parts.Add(
                $"{Sanitize(request.Method, 10)} " +
                $"{Sanitize(request.Endpoint, 120)}");
        }

        // HTTP-статус.
        if (request.StatusCode.HasValue)
        {
            parts.Add($"HTTP {request.StatusCode.Value}");
        }

        // Полное время запроса.
        if (metrics.Duration)
        {
            parts.Add(
                FormatSeconds(request.DurationSeconds));
        }

        // Результат выполнения.
        if (request.IsCancelled)
        {
            parts.Add(
                _localization["Request.Cancelled"]);
        }
        else if (request.IsTimedOut)
        {
            parts.Add(
                _localization["Request.TimeoutShort"]);
        }
        else if (request.IsStreamAborted)
        {
            parts.Add(
                _localization["Request.StreamAborted"]);
        }
        else if (!string.IsNullOrWhiteSpace(
                     request.ErrorType))
        {
            parts.Add(
                Sanitize(request.ErrorType, 100));
        }
        else if (request.StatusCode is >= 400)
        {
            parts.Add(
                GetHttpErrorDescription(
                    request.StatusCode.Value));
        }

        // Метрики генерации показываем для успешных
        // запросов чата.
        if (request.IsSuccessful &&
            !request.IsModelRequest &&
            !request.IsHealthCheck)
        {
            AddGenerationMetrics(
                parts,
                request,
                metrics);

            if (request.IsStreaming)
            {
                parts.Add("SSE");
            }
        }

        // Дополнительная диагностика.
        AddDiagnostics(
            parts,
            request,
            diagnostics);

        return Sanitize(
            string.Join(" | ", parts),
            2048);
    }

    private static void AddGenerationMetrics(
        List<string> parts,
        RequestLogData request,
        MetricsOptions metrics)
    {
        if (metrics.TTFT)
        {
            parts.Add(
                $"TTFT {FormatSeconds(request.TTFTSeconds)}");
        }

        var tokens = new List<string>(2);

        if (metrics.InputTokens)
        {
            tokens.Add(
                $"↑{FormatCount(request.InputTokens)}");
        }

        if (metrics.OutputTokens)
        {
            tokens.Add(
                $"↓{FormatCount(request.OutputTokens)}");
        }

        if (tokens.Count > 0)
        {
            parts.Add(string.Join(" ", tokens));
        }

        if (metrics.CachedTokens)
        {
            parts.Add(
                $"CACHE {FormatCount(request.CachedTokens)}");
        }

        if (metrics.TokensPerSecond)
        {
            var speed = request.TokensPerSecond;

            parts.Add(
                speed.HasValue && double.IsFinite(speed.Value)
                    ? speed.Value.ToString(
                        "F1",
                        CultureInfo.InvariantCulture) + " t/s"
                    : "— t/s");
        }

        if (metrics.ToolCalls)
        {
            parts.Add(
                $"TOOLS {FormatCount(request.ToolCalls)}");
        }
    }

    private static void AddDiagnostics(
        List<string> parts,
        RequestLogData request,
        DiagnosticsOptions diagnostics)
    {
        if (diagnostics.ShowInteractionId &&
            !string.IsNullOrWhiteSpace(
                request.InteractionId))
        {
            var id = FormatSessionId(
                request.InteractionId,
                false);

            parts.Add($"INT {id}");
        }

        if (diagnostics.ShowResponseSize &&
            request.ResponseBytes.HasValue)
        {
            var size = request.ResponseBytes.Value / 1024.0;

            parts.Add(
                size.ToString(
                    "F2",
                    CultureInfo.InvariantCulture) + " KB");
        }

        if (diagnostics.ShowResponseHeadersTime &&
            request.ResponseHeadersMilliseconds.HasValue)
        {
            parts.Add(
                $"HEADERS " +
                $"{request.ResponseHeadersMilliseconds.Value}ms");
        }

        if (diagnostics.ShowSessionResolutionMethod &&
            !string.IsNullOrWhiteSpace(
                request.SessionResolutionMethod))
        {
            parts.Add(
                Sanitize(
                    request.SessionResolutionMethod,
                    50));
        }
    }

    private string GetHttpErrorDescription(
        int statusCode)
    {
        return statusCode switch
        {
            400 => _localization["Http.BadRequest"],

            401 => _localization["Http.Unauthorized"],

            403 => _localization["Http.Forbidden"],

            404 => _localization["Http.NotFound"],

            408 => _localization["Http.RequestTimeout"],

            429 => _localization["Request.RateLimitExceeded"],

            500 => _localization["Http.InternalServerError"],

            502 => _localization["Http.BadGateway"],

            503 => _localization["Http.ServiceUnavailable"],

            504 => _localization["Http.GatewayTimeout"],

            _ => _localization["Common.Error"]
        };
    }

    /// <summary>
    /// Форматирует идентификатор сессии.
    /// </summary>
    public static string FormatSessionId(
        string? sessionId,
        bool full)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return "--------";

        return Sanitize(
            sessionId,
            full ? 64 : 8);
    }

    /// <summary>
    /// Форматирует инициатора запроса.
    /// </summary>
    public static string FormatInitiator(
        string? initiator)
    {
        return initiator?.ToLowerInvariant() switch
        {
            "user" => "USER",
            "agent" => "AGENT",
            _ => "OTHER"
        };
    }

    /// <summary>
    /// Форматирует длительность операции.
    /// </summary>
    private static string FormatSeconds(
        double? seconds)
    {
        if (!seconds.HasValue ||
            !double.IsFinite(seconds.Value) ||
            seconds.Value < 0)
        {
            return "—";
        }

        return seconds.Value.ToString(
            "F2",
            CultureInfo.InvariantCulture) + "s";
    }

    private static string FormatCount(long? value)
    {
        return value?.ToString(
            CultureInfo.InvariantCulture) ?? "—";
    }

    /// <summary>
    /// Форматирует дату и время события.
    /// </summary>
    public static string FormatTimestamp(
        AdapterLogEntry entry,
        ConsoleSettings settings)
    {
        return entry.Timestamp.ToString(
            settings.TimestampFormat,
            CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Возвращает краткое название уровня логирования.
    /// </summary>
    public static string GetLevelName(LogLevel level)
    {
        return level switch
        {
            LogLevel.Trace => "TRC",
            LogLevel.Debug => "DBG",
            LogLevel.Information => "INF",
            LogLevel.Warning => "WRN",
            LogLevel.Error => "ERR",
            LogLevel.Critical => "FTL",
            _ => "UNK"
        };
    }

    /// <summary>
    /// Удаляет управляющие символы и ограничивает
    /// максимальную длину выводимой строки.
    /// </summary>
    public static string Sanitize(
        string? value,
        int maxLength = 256)
    {
        if (string.IsNullOrEmpty(value) ||
            maxLength <= 0)
        {
            return string.Empty;
        }

        var result = new StringBuilder(
            Math.Min(value.Length, maxLength));

        foreach (var rune in value.EnumerateRunes())
        {
            if (result.Length +
                rune.Utf16SequenceLength > maxLength)
            {
                break;
            }

            var category = Rune.GetUnicodeCategory(rune);

            if (category is
                UnicodeCategory.Control or
                UnicodeCategory.Format or
                UnicodeCategory.LineSeparator or
                UnicodeCategory.ParagraphSeparator)
            {
                result.Append(' ');
                continue;
            }

            result.Append(rune.ToString());
        }

        return result.ToString().Trim();
    }
}
