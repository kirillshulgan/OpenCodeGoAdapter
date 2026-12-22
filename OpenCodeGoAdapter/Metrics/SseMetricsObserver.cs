using System.Globalization;
using System.Text;
using System.Text.Json;
using OpenCodeGoAdapter.Logging;

namespace OpenCodeGoAdapter.Metrics;

/// <summary>
/// Incrementally observes Server-Sent Events without changing
/// the response bytes forwarded to the downstream client.
/// </summary>
public sealed class SseMetricsObserver
{
    private static readonly Encoding Utf8 =
        new UTF8Encoding(
            encoderShouldEmitUTF8Identifier: false,
            throwOnInvalidBytes: false);

    private readonly RequestMetrics _metrics;
    private readonly AdapterLogger _logger;
    private readonly int _maxEventSize;

    private readonly MemoryStream _lineBuffer = new();
    private readonly StringBuilder _data = new();

    private readonly HashSet<string> _toolCallKeys =
        new(StringComparer.Ordinal);

    private readonly Dictionary<string, string> _toolCallAliases =
        new(StringComparer.Ordinal);

    private long _eventSize;

    private bool _lineHasBytes;
    private bool _eventDiscarded;
    private bool _hasData;
    private bool _skipLeadingLineFeed;
    private bool _isFirstLine = true;
    private const int MaxToolAliases = 4096;
    private const int MaxToolIdChars = 256;
    private bool _toolLimitExceeded;
    private bool _sawDelta;
    private bool _completed;

    private bool _invalidEventDiagnosticWritten;
    private bool _oversizedEventDiagnosticWritten;

    public SseMetricsObserver(
        RequestMetrics metrics,
        int maxEventSize,
        AdapterLogger logger)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(logger);

        if (maxEventSize <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxEventSize));
        }

        _metrics = metrics;
        _maxEventSize = maxEventSize;
        _logger = logger;
    }

    /// <summary>
    /// Gets whether a terminal [DONE] event was observed.
    /// </summary>
    public bool DoneReceived { get; private set; }

    /// <summary>
    /// Gets the number of successfully parsed JSON events.
    /// </summary>
    public int ObservedEventCount { get; private set; }

    /// <summary>
    /// Gets the number of malformed JSON events.
    /// </summary>
    public int InvalidEventCount { get; private set; }

    /// <summary>
    /// Gets the number of events skipped because they exceeded
    /// the configured size limit.
    /// </summary>
    public int OversizedEventCount { get; private set; }

    /// <summary>
    /// Observes a newly received response fragment.
    /// The arrival timestamp is captured by the caller before
    /// forwarding the bytes to the downstream client.
    /// </summary>
    public void Append(
        ReadOnlySpan<byte> bytes,
        double arrivalSeconds)
    {
        if (_completed ||
            DoneReceived ||
            bytes.IsEmpty)
        {
            return;
        }

        // A CR at the end of the previous network fragment may be
        // followed by an LF at the beginning of this fragment.

        if (_skipLeadingLineFeed)
        {
            _skipLeadingLineFeed = false;

            if (bytes[0] == (byte)'\n')
            {
                bytes = bytes[1..];

                if (bytes.IsEmpty)
                {
                    return;
                }
            }
        }

        while (!bytes.IsEmpty)
        {
            var delimiterIndex = bytes.IndexOfAny(
                (byte)'\r',
                (byte)'\n');

            if (delimiterIndex < 0)
            {
                AppendLineFragment(bytes);

                return;
            }

            if (delimiterIndex > 0)
            {
                AppendLineFragment(
                    bytes[..delimiterIndex]);
            }

            var delimiter = bytes[delimiterIndex];

            bytes = bytes[(delimiterIndex + 1)..];

            if (delimiter == (byte)'\r')
            {
                if (!bytes.IsEmpty &&
                    bytes[0] == (byte)'\n')
                {
                    bytes = bytes[1..];
                }
                else
                {
                    _skipLeadingLineFeed = true;
                }
            }

            CompleteLine(arrivalSeconds);

            if (DoneReceived)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Completes observation at the end of the upstream stream.
    /// A final event without a trailing blank line is processed
    /// when it forms a complete payload.
    /// </summary>
    public void Complete(double arrivalSeconds)
    {
        if (_completed)
        {
            return;
        }

        _completed = true;

        if (DoneReceived)
        {
            SetToolCallCount();

            return;
        }

        if (_lineHasBytes)
        {
            CompleteLine(arrivalSeconds);
        }

        if (!DoneReceived)
        {
            if (_eventDiscarded)
            {
                ResetEvent();
            }
            else if (_hasData)
            {
                DispatchEvent(arrivalSeconds);
            }
        }

        SetToolCallCount();
    }

    private void AppendLineFragment(
        ReadOnlySpan<byte> fragment)
    {
        if (fragment.IsEmpty)
        {
            return;
        }

        _lineHasBytes = true;

        if (_eventDiscarded)
        {
            return;
        }

        if (fragment.Length > _maxEventSize ||
            _eventSize + fragment.Length > _maxEventSize)
        {
            MarkEventTooLarge();

            return;
        }

        _eventSize += fragment.Length;

        _lineBuffer.Write(fragment);
    }

    private void CompleteLine(double arrivalSeconds)
    {
        var isBlankLine = !_lineHasBytes;

        _lineHasBytes = false;

        if (_eventDiscarded)
        {
            _lineBuffer.SetLength(0);

            if (isBlankLine)
            {
                ResetEvent();
            }

            return;
        }

        if (isBlankLine)
        {
            DispatchEvent(arrivalSeconds);

            return;
        }

        ProcessLine();
    }

    private void ProcessLine()
    {
        var length = checked((int)_lineBuffer.Length);

        var line = Utf8.GetString(
            _lineBuffer.GetBuffer(),
            0,
            length);

        _lineBuffer.SetLength(0);

        if (_isFirstLine)
        {
            _isFirstLine = false;

            // Ignore a UTF-8 BOM at the beginning of the stream.

            if (line.Length > 0 && line[0] == '\uFEFF')
            {
                line = line[1..];
            }
        }

        if (line.Length == 0 || line[0] == ':')
        {
            return;
        }

        var colonIndex = line.IndexOf(':');

        var fieldName = colonIndex >= 0
            ? line[..colonIndex]
            : line;

        if (!string.Equals(
                fieldName,
                "data",
                StringComparison.Ordinal))
        {
            return;
        }

        var value = colonIndex >= 0
            ? line[(colonIndex + 1)..]
            : string.Empty;

        // According to the SSE format, only one optional space
        // immediately after the colon is removed.

        if (value.Length > 0 && value[0] == ' ')
        {
            value = value[1..];
        }

        if (_hasData)
        {
            _data.Append('\n');
        }

        _data.Append(value);

        _hasData = true;
    }

    private void DispatchEvent(double arrivalSeconds)
    {
        if (!_hasData)
        {
            ResetEvent();

            return;
        }

        var payload = _data.ToString();

        ResetEvent();

        if (string.IsNullOrWhiteSpace(payload))
        {
            return;
        }

        if (string.Equals(
                payload,
                "[DONE]",
                StringComparison.Ordinal))
        {
            DoneReceived = true;

            SetToolCallCount();

            return;
        }

        try
        {
            using var document =
                JsonDocument.Parse(payload);

            ObservedEventCount++;

            ObservePayload(
                document.RootElement,
                arrivalSeconds);
        }
        catch (JsonException)
        {
            InvalidEventCount++;

            // Avoid flooding the Debug log when an upstream server
            // repeatedly sends malformed or unsupported events.

            if (!_invalidEventDiagnosticWritten)
            {
                _invalidEventDiagnosticWritten = true;

                _logger.Debug(
                    "Response.InvalidEvent");
            }
        }
    }

    private void ObservePayload(
        JsonElement root,
        double arrivalSeconds)
    {
        if (_metrics.Options.RequiresUsageInspection &&
            UsageParser.TryParse(
                root,
                out var usage, _metrics.Options))
        {
            _metrics.ApplyUsage(usage);
        }

        if (!_metrics.Options.RequiresTokenTiming &&
            !_metrics.Options.ToolCalls)
        {
            return;
        }

        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty(
                "choices",
                out var choices) ||
            choices.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var choicePosition = 0;

        foreach (var choice in choices.EnumerateArray())
        {
            var position = choicePosition++;

            if (choice.ValueKind != JsonValueKind.Object ||
                !choice.TryGetProperty(
                    "delta",
                    out var delta) ||
                delta.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (_metrics.Options.RequiresTokenTiming &&
                HasNonEmptyTextContent(delta))
            {
                // A role-only delta or an empty content string
                // does not represent the first generated text.

                _metrics.MarkTextDelta(
                    arrivalSeconds);
            }

            if (_metrics.Options.ToolCalls && !_toolLimitExceeded)
            {
                _sawDelta = true;
                ObserveToolCalls(
                    delta,
                    GetChoiceKey(choice, position));
            }
        }

        SetToolCallCount();
    }

    private void ObserveToolCalls(
        JsonElement delta,
        string choiceKey)
    {
        if (!delta.TryGetProperty(
                "tool_calls",
                out var toolCalls) ||
            toolCalls.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var toolCall in toolCalls.EnumerateArray())
        {
            if (toolCall.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            string? positionAlias = null;
            string? idAlias = null;

            if (TryGetNonNegativeIndex(
                    toolCall,
                    "index",
                    out var toolIndex))
            {
                positionAlias =
                    $"{choiceKey}|index:" +
                    toolIndex.ToString(
                        CultureInfo.InvariantCulture);
            }

            if (toolCall.TryGetProperty(
                    "id",
                    out var idElement) &&
                idElement.ValueKind == JsonValueKind.String)
            {
                var id = idElement.GetString();
                if (id?.Length > MaxToolIdChars)
                {
                    StopCountingTools();
                    return;
                }

                if (!string.IsNullOrWhiteSpace(id))
                {
                    idAlias = $"{choiceKey}|id:{id}";
                }
            }

            // Fragments without either an index or an ID cannot
            // be reliably correlated with previous fragments.

            if (positionAlias is null && idAlias is null)
            {
                continue;
            }

            string? canonicalKey = null;

            if (positionAlias is not null &&
                _toolCallAliases.TryGetValue(
                    positionAlias,
                    out var positionKey))
            {
                canonicalKey = positionKey;
            }

            if (idAlias is not null &&
                _toolCallAliases.TryGetValue(
                    idAlias,
                    out var idKey))
            {
                if (canonicalKey is null)
                {
                    canonicalKey = idKey;
                }
                else if (!string.Equals(
                             canonicalKey,
                             idKey,
                             StringComparison.Ordinal))
                {
                    // Reconcile conflicting aliases defensively.

                    _toolCallKeys.Remove(idKey);
                }
            }

            canonicalKey ??=
                positionAlias ?? idAlias;

            if (canonicalKey is null)
            {
                continue;
            }

            var newAliases = 0;
            if (positionAlias != null && !_toolCallAliases.ContainsKey(positionAlias))
                newAliases++;
            if (idAlias != null && !_toolCallAliases.ContainsKey(idAlias))
                newAliases++;
            if (_toolCallAliases.Count + newAliases > MaxToolAliases)
            {
                StopCountingTools();
                return;
            }

            _toolCallKeys.Add(canonicalKey);

            if (positionAlias is not null)
            {
                _toolCallAliases[positionAlias] =
                    canonicalKey;
            }

            if (idAlias is not null)
            {
                _toolCallAliases[idAlias] =
                    canonicalKey;
            }
        }
    }

    private void StopCountingTools()
    {
        _toolLimitExceeded = true;
        _toolCallAliases.Clear();
        _toolCallKeys.Clear();
        _metrics.ClearToolCallCount();
    }

    private void SetToolCallCount()
    {
        if (_metrics.Options.ToolCalls && _sawDelta && !_toolLimitExceeded)
        {
            _metrics.SetToolCallCount(
                _toolCallKeys.Count);
        }
    }

    private static bool HasNonEmptyTextContent(
        JsonElement delta)
    {
        if (!delta.TryGetProperty(
                "content",
                out var content))
        {
            return false;
        }

        if (content.ValueKind == JsonValueKind.String)
        {
            var text = content.GetString();

            return !string.IsNullOrEmpty(text);
        }

        // Some OpenAI-compatible providers use content parts.

        if (content.ValueKind == JsonValueKind.Array)
        {
            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.String)
                {
                    var text = part.GetString();

                    if (!string.IsNullOrEmpty(text))
                    {
                        return true;
                    }

                    continue;
                }

                if (part.ValueKind != JsonValueKind.Object ||
                    !part.TryGetProperty(
                        "text",
                        out var textElement) ||
                    textElement.ValueKind !=
                        JsonValueKind.String)
                {
                    continue;
                }

                var partText = textElement.GetString();

                if (!string.IsNullOrEmpty(partText))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string GetChoiceKey(
        JsonElement choice,
        int position)
    {
        if (TryGetNonNegativeIndex(
                choice,
                "index",
                out var index))
        {
            return "choice-index:" +
                   index.ToString(
                       CultureInfo.InvariantCulture);
        }

        return "choice-position:" +
               position.ToString(
                   CultureInfo.InvariantCulture);
    }

    private static bool TryGetNonNegativeIndex(
        JsonElement element,
        string propertyName,
        out long index)
    {
        index = default;

        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(
                propertyName,
                out var property))
        {
            return false;
        }

        if (property.ValueKind == JsonValueKind.Number &&
            property.TryGetInt64(out index) &&
            index >= 0)
        {
            return true;
        }

        index = default;

        if (property.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var value = property.GetString();

        return long.TryParse(
                   value,
                   NumberStyles.Integer,
                   CultureInfo.InvariantCulture,
                   out index)
               && index >= 0;
    }

    private void MarkEventTooLarge()
    {
        if (!_eventDiscarded)
        {
            OversizedEventCount++;

            if (!_oversizedEventDiagnosticWritten)
            {
                _oversizedEventDiagnosticWritten = true;

                _logger.Debug(
                    "Response.EventTooLarge");
            }
        }

        _eventDiscarded = true;
        _eventSize = 0;
        _hasData = false;

        _lineBuffer.SetLength(0);
        _data.Clear();
    }

    private void ResetEvent()
    {
        _eventSize = 0;
        _eventDiscarded = false;
        _hasData = false;

        _lineBuffer.SetLength(0);
        _data.Clear();
    }
}
