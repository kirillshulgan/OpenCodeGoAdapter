namespace OpenCodeGoAdapter.Sessions;

/// <summary>
/// Contains the resolved adapter session identifier and
/// non-content metadata extracted from an incoming request.
/// </summary>
public sealed record SessionResolutionResult
{
    /// <summary>
    /// Gets the adapter-generated conversation identifier.
    /// </summary>
    public required string SessionId { get; init; }
    public string? Profile { get; init; }
    public string? ApiPath { get; init; }

    /// <summary>
    /// Gets the method used to resolve the session identifier.
    /// </summary>
    public required SessionResolutionMethodEnum ResolutionMethod
    {
        get;
        init;
    }

    /// <summary>
    /// Gets the original x-interaction-id header value.
    /// </summary>
    public string? InteractionId { get; init; }

    /// <summary>
    /// Gets the request initiator, such as user or agent.
    /// </summary>
    public string? Initiator { get; init; }

    /// <summary>
    /// Gets the requested AI model.
    /// </summary>
    public string? Model { get; init; }

    /// <summary>
    /// Gets the number of messages included in the request.
    /// </summary>
    public int? MessageCount { get; init; }

    /// <summary>
    /// Gets the number of tool definitions available to the model.
    /// </summary>
    public int? AvailableToolCount { get; init; }

    /// <summary>
    /// Gets whether the client requested a streaming response.
    /// </summary>
    public bool? IsStreamingRequested { get; init; }

    /// <summary>
    /// Gets whether the client requested usage information
    /// in the streaming response.
    /// </summary>
    public bool? IncludeUsageRequested { get; init; }

    /// <summary>
    /// Gets whether the request body was successfully parsed
    /// as a JSON object.
    /// </summary>
    public bool IsPayloadParsed { get; init; }

    /// <summary>
    /// Gets whether the session was resolved using
    /// a conversation anchor.
    /// </summary>
    public bool HasConversationAnchor =>
        ResolutionMethod ==
        SessionResolutionMethodEnum.ConversationAnchor;

    /// <summary>
    /// Gets whether a fallback mechanism was used.
    /// </summary>
    public bool IsFallback =>
        ResolutionMethod ==
        SessionResolutionMethodEnum.InteractionFallback;

    /// <summary>
    /// Gets whether a temporary session identifier was generated.
    /// </summary>
    public bool IsTemporary =>
        ResolutionMethod ==
        SessionResolutionMethodEnum.Temporary;

    /// <summary>
    /// Gets whether the request was initiated by the user.
    /// </summary>
    public bool IsUserInitiated =>
        string.Equals(
            Initiator,
            "user",
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Gets whether the request was initiated by the agent.
    /// </summary>
    public bool IsAgentInitiated =>
        string.Equals(
            Initiator,
            "agent",
            StringComparison.OrdinalIgnoreCase);
}
