namespace AgentRecall.Core.Domain;

/// <summary>
/// How many prompts one chat has sent through the prompt hook. Retrievals only exist for prompts
/// that injected something, so they cannot tell when a chat reaches its next summary; this row
/// counts every prompt the hook saw.
/// </summary>
public sealed class ChatSession
{
    public int Id { get; set; }

    /// <summary>The host's conversation id.</summary>
    public string SessionId { get; set; } = string.Empty;

    /// <summary>Prompts the hook has seen in this chat.</summary>
    public int PromptCount { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
