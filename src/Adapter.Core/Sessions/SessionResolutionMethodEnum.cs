namespace OpenCodeGoAdapter.Sessions;

/// <summary>
/// Specifies how the adapter resolved the conversation identifier.
/// </summary>
public enum SessionResolutionMethodEnum
{
    /// <summary>
    /// The identifier was derived from the first usable
    /// user message in the conversation history.
    /// </summary>
    ConversationAnchor = 0,

    /// <summary>
    /// The identifier was derived from the x-interaction-id header
    /// because a conversation anchor was unavailable.
    /// </summary>
    InteractionFallback = 1,

    /// <summary>
    /// A temporary identifier was generated because neither
    /// a conversation anchor nor an interaction ID was available.
    /// </summary>
    Temporary = 2,
    OpenCode = 3
}
