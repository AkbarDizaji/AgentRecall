namespace AgentRecall.Core.Abstractions;

/// <summary>
/// Produces vector embeddings for text, so recall can match a rule by meaning — and across
/// languages — rather than only by shared words.
/// </summary>
public interface IEmbeddingProvider
{
    /// <summary>
    /// Whether this provider can actually produce embeddings. When false, the
    /// search service runs keyword-only and never calls <see cref="EmbedAsync"/>.
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>The dimensionality of produced vectors (0 when unavailable).</summary>
    int Dimensions { get; }

    /// <summary>
    /// Names the model, so stored vectors are only ever compared with vectors from the same one.
    /// </summary>
    string ModelId { get; }

    /// <summary>Embeds a single piece of text into a dense vector.</summary>
    ValueTask<float[]> EmbedAsync(string text, CancellationToken cancellationToken = default);
}
