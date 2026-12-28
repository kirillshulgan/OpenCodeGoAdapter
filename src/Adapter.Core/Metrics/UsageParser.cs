using OpenCodeGoAdapter.Configuration;
using System.Text.Json;

namespace OpenCodeGoAdapter.Metrics;

/// <summary>
/// Represents token usage reported by an upstream provider.
/// </summary>
public readonly record struct TokenUsage(
    long? InputTokens,
    long? OutputTokens,
    long? CachedTokens)
{
    public bool HasData =>
        InputTokens.HasValue ||
        OutputTokens.HasValue ||
        CachedTokens.HasValue;

    public long? TotalTokens =>
        InputTokens.HasValue &&
        OutputTokens.HasValue
            ? InputTokens.Value + OutputTokens.Value
            : null;

    public double? CacheHitPercentage =>
        InputTokens is > 0 &&
        CachedTokens.HasValue
            ? CachedTokens.Value * 100.0 /
              InputTokens.Value
            : null;
}

/// <summary>
/// Extracts token usage from OpenAI-compatible JSON responses.
/// </summary>
public static class UsageParser
{
    /// <summary>
    /// Parses a complete JSON response or SSE JSON payload.
    /// </summary>
    public static bool TryParse(
        ReadOnlyMemory<byte> json,
        out TokenUsage usage)
    {
        usage = default;

        if (json.IsEmpty)
        {
            return false;
        }

        try
        {
            using var document =
                JsonDocument.Parse(json);

            return TryParse(
                document.RootElement,
                out usage);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Extracts usage information from a response root object.
    /// </summary>
    public static bool TryParse(
        JsonElement root,
        out TokenUsage usage,
        MetricsOptions? options = null)
    {
        usage = default;

        if (root.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!root.TryGetProperty(
                "usage",
                out var usageElement))
        {
            return false;
        }

        return TryParseUsage(
            usageElement,
            out usage, options);
    }

    /// <summary>
    /// Extracts token counts from a usage object.
    /// </summary>
    public static bool TryParseUsage(
        JsonElement usageElement,
        out TokenUsage usage,
        MetricsOptions? options = null)
    {
        usage = default;

        if (usageElement.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var inputTokens = options is { InputTokens: false, CachedTokens: false }
            ? null
            : GetNonNegativeInt64(usageElement, "prompt_tokens")
                ?? GetNonNegativeInt64(usageElement, "input_tokens");

        var outputTokens = options is { OutputTokens: false, TokensPerSecond: false }
            ? null
            : GetNonNegativeInt64(usageElement, "completion_tokens")
                ?? GetNonNegativeInt64(usageElement, "output_tokens");

        var cachedTokens = options is { CachedTokens: false } ? null : GetCachedTokens(usageElement);

        // Cached tokens are a subset of the input tokens.

        if (cachedTokens.HasValue &&
            inputTokens.HasValue &&
            cachedTokens.Value > inputTokens.Value)
        {
            cachedTokens = null;
        }

        usage = new TokenUsage(
            inputTokens,
            outputTokens,
            cachedTokens);

        return usage.HasData;
    }

    /// <summary>
    /// Extracts the number of tool calls from a complete
    /// non-streaming chat completion response.
    /// </summary>
    public static bool TryGetToolCallCount(
        JsonElement root,
        out int count)
    {
        count = 0;

        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty(
                "choices",
                out var choices) ||
            choices.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var hasMessage = false;

        foreach (var choice in choices.EnumerateArray())
        {
            if (choice.ValueKind != JsonValueKind.Object ||
                !choice.TryGetProperty(
                    "message",
                    out var message) ||
                message.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            hasMessage = true;

            if (!message.TryGetProperty(
                    "tool_calls",
                    out var toolCalls))
            {
                continue;
            }

            if (toolCalls.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            if (toolCalls.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            count += toolCalls.GetArrayLength();
        }

        return hasMessage;
    }

    private static long? GetCachedTokens(
        JsonElement usageElement)
    {
        var cachedTokens =
            GetNestedNonNegativeInt64(
                usageElement,
                "prompt_tokens_details",
                "cached_tokens");

        cachedTokens ??=
            GetNestedNonNegativeInt64(
                usageElement,
                "input_tokens_details",
                "cached_tokens");

        cachedTokens ??=
            GetNonNegativeInt64(
                usageElement,
                "cached_tokens");

        return cachedTokens;
    }

    private static long? GetNestedNonNegativeInt64(
        JsonElement element,
        string objectName,
        string propertyName)
    {
        if (!element.TryGetProperty(
                objectName,
                out var nested) ||
            nested.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return GetNonNegativeInt64(
            nested,
            propertyName);
    }

    private static long? GetNonNegativeInt64(
        JsonElement element,
        string propertyName)
    {
        if (!element.TryGetProperty(
                propertyName,
                out var property) ||
            property.ValueKind != JsonValueKind.Number)
        {
            return null;
        }

        if (!property.TryGetInt64(out var value))
        {
            return null;
        }

        // A defensive upper bound prevents malformed values
        // from overflowing normal request-level calculations.

        if (value < 0 || value > int.MaxValue)
        {
            return null;
        }

        return value;
    }
}
