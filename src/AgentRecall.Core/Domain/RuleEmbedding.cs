namespace AgentRecall.Core.Domain;

/// <summary>
/// A rule's trigger embedded by one model. Kept so a prompt is compared with stored vectors
/// rather than re-embedding every rule on every prompt; <see cref="TextHash"/> says when the
/// trigger has changed and the vector is stale.
/// </summary>
public sealed class RuleEmbedding
{
    public int Id { get; set; }

    public int RuleId { get; set; }

    /// <summary>The model that made the vector.</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>Hash of the text that was embedded.</summary>
    public string TextHash { get; set; } = string.Empty;

    /// <summary>The unit-length vector.</summary>
    public float[] Vector { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; }
}
