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

    /// <summary>
    /// True once a prompt in this chat borrowed the embedding model from a running MCP server, so a
    /// later prompt that finds none knows the server went away rather than never having started.
    /// </summary>
    public bool SharedModelSeen { get; set; }

    /// <summary>True once the user has been told the shared model server is gone, until it is back.</summary>
    public bool SharedModelLossReported { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
