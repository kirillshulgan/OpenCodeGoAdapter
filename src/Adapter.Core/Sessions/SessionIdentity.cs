using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Logging;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OpenCodeGoAdapter.Sessions;

/// <summary>
/// Resolves adapter conversation identifiers and extracts
/// non-content metadata from incoming chat completion requests.
/// </summary>
public sealed class SessionIdentity(AdapterLogger logger, OpenCodeAdapterOptions options)
{
    private const string ConversationAnchorPrefix =
        "conversation-anchor:";

    private const string InteractionPrefix =
        "interaction:";

    public async ValueTask<SessionResolutionResult> ResolveAsync(Stream body, ProfileSettings? profile,
        string? nativeId, string? interactionId, string? initiator, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var mode = profile?.Compatibility ?? ClientMode.Copilot;
        if (mode is not (ClientMode.OpenCode or ClientMode.Auto) ||
            string.IsNullOrWhiteSpace(nativeId) || nativeId.Length > 256)
            nativeId = null;
        var desktop = mode == ClientMode.OpenCode || nativeId != null;
        var copilot = mode == ClientMode.Copilot || (mode == ClientMode.Auto && !desktop &&
            (interactionId != null || initiator != null));
        if (!copilot) interactionId = initiator = null;

        string? conversationSessionId = null;
        string? model = null;

        int? messageCount = null;
        int? availableToolCount = null;

        bool? isStreamingRequested = null;
        bool? includeUsageRequested = null;

        var isPayloadParsed = false;

        try
        {
            body.Position = 0;

            using var document =
                await JsonDocument.ParseAsync(
                    body,
                    cancellationToken: token);

            var root = document.RootElement;

            if (root.ValueKind == JsonValueKind.Object)
            {
                isPayloadParsed = true;

                model = GetStringProperty(
                    root,
                    "model");

                isStreamingRequested = GetBooleanProperty(
                    root,
                    "stream");

                includeUsageRequested =
                    GetIncludeUsageRequested(root);

                availableToolCount = GetArrayLength(
                    root,
                    "tools");

                if (root.TryGetProperty(
                        "messages",
                        out var messages) &&
                    messages.ValueKind == JsonValueKind.Array)
                {
                    messageCount = messages.GetArrayLength();

                    conversationSessionId = !(copilot || desktop) ? null :
                        ResolveConversationAnchor(
                            messages,
                            token);
                }
            }
            else
            {
                logger.Debug("Request.InvalidPayload");
            }
        }
        catch (JsonException)
        {
            logger.Debug("Request.InvalidJson");
        }
        finally
        {
            // Restore the original request body so it can be
            // forwarded to the upstream provider unchanged.
            body.Position = 0;
        }

        token.ThrowIfCancellationRequested();

        string sessionId;
        SessionResolutionMethodEnum resolutionMethod;

        if (nativeId is { Length: <= 256 })
        {
            sessionId = HashToGuid("opencode:" + nativeId);
            resolutionMethod = SessionResolutionMethodEnum.OpenCode;
        }
        else if (conversationSessionId is not null)
        {
            sessionId = conversationSessionId;

            resolutionMethod =
                SessionResolutionMethodEnum.ConversationAnchor;
        }
        else if (!string.IsNullOrWhiteSpace(interactionId))
        {
            sessionId = HashToGuid(
                $"{InteractionPrefix}{interactionId}");

            resolutionMethod =
                SessionResolutionMethodEnum.InteractionFallback;

            logger.Session(
                LogLevel.Debug,
                sessionId,
                "Session.InteractionFallback");
        }
        else
        {
            sessionId = Guid.NewGuid().ToString("D");

            resolutionMethod =
                SessionResolutionMethodEnum.Temporary;

            logger.Session(
                LogLevel.Debug,
                sessionId,
                "Session.Temporary");
        }

        token.ThrowIfCancellationRequested();

        if (profile is not null)
            sessionId = HashToGuid(profile.Identity + ":" + sessionId);

        return new SessionResolutionResult
        {
            SessionId = sessionId,
            Profile = SafeMetadata(profile?.Label),
            ApiPath = profile is null ? null : SafeMetadata(new Uri(profile.Url).AbsolutePath.TrimEnd('/')),

            ResolutionMethod = resolutionMethod,

            InteractionId = SafeMetadata(interactionId),

            Initiator = initiator?.ToLowerInvariant() switch
            {
                "user" => "user",
                "agent" => "agent",
                null => null,
                _ => "other"
            },

            Model = SafeMetadata(model),

            MessageCount = messageCount,

            AvailableToolCount = availableToolCount,

            IsStreamingRequested = isStreamingRequested,

            IncludeUsageRequested = includeUsageRequested,

            IsPayloadParsed = isPayloadParsed
        };
    }

    /// <summary>
    /// Resolves a deterministic conversation identifier using
    /// the first usable user message in the request history.
    /// </summary>
    private static string? ResolveConversationAnchor(
        JsonElement messages,
        CancellationToken cancellationToken)
    {
        foreach (var message in messages.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (message.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (!message.TryGetProperty(
                    "role",
                    out var role) ||
                role.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            if (!role.ValueEquals("user"))
            {
                continue;
            }

            if (!message.TryGetProperty(
                    "content",
                    out var content))
            {
                continue;
            }

            var text = ExtractMessageText(
                content,
                cancellationToken);

            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            return HashToGuid(
                $"{ConversationAnchorPrefix}{text}");
        }

        return null;
    }

    /// <summary>
    /// Extracts the first usable text value from a string
    /// or multimodal message content.
    /// </summary>
    private static string? ExtractMessageText(
        JsonElement content,
        CancellationToken cancellationToken)
    {
        if (content.ValueKind == JsonValueKind.String)
        {
            return content.GetString();
        }

        if (content.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var part in content.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (part.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (!part.TryGetProperty(
                    "text",
                    out var textElement) ||
                textElement.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var text = textElement.GetString();

            if (!string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }

        return null;
    }

    /// <summary>
    /// Extracts the stream_options.include_usage value.
    /// </summary>
    private static bool? GetIncludeUsageRequested(
        JsonElement root)
    {
        if (!root.TryGetProperty(
                "stream_options",
                out var streamOptions) ||
            streamOptions.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return GetBooleanProperty(
            streamOptions,
            "include_usage");
    }

    /// <summary>
    /// Gets a string property without performing type conversions.
    /// </summary>
    private static string? GetStringProperty(
        JsonElement element,
        string propertyName)
    {
        if (!element.TryGetProperty(
                propertyName,
                out var property) ||
            property.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var value = property.GetString();

        return string.IsNullOrWhiteSpace(value)
            ? null
            : value;
    }

    /// <summary>
    /// Gets a nullable Boolean property.
    /// </summary>
    private static bool? GetBooleanProperty(
        JsonElement element,
        string propertyName)
    {
        if (!element.TryGetProperty(
                propertyName,
                out var property))
        {
            return null;
        }

        return property.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    /// <summary>
    /// Gets the number of elements in a JSON array property.
    /// </summary>
    private static int? GetArrayLength(
        JsonElement element,
        string propertyName)
    {
        if (!element.TryGetProperty(
                propertyName,
                out var property) ||
            property.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        return property.GetArrayLength();
    }

    /// <summary>
    /// Produces a deterministic GUID representation using the
    /// existing adapter-compatible SHA-256 conversion algorithm.
    /// </summary>
    private static string HashToGuid(string input)
    {
        var hash = SHA256.HashData(
            Encoding.UTF8.GetBytes(input));

        return new Guid(
            hash.AsSpan(0, 16)).ToString("D");
    }

    private string? SafeMetadata(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        return options.ContainsSensitiveData(value) ? null : value;
    }
}
