using System.Security.Cryptography;
using System.Text;
using AgentRecall.Core.Abstractions;
using AgentRecall.Core.Configuration;
using AgentRecall.Core.Domain;

namespace AgentRecall.Core.Search;

/// <summary>How close a rule is to a prompt in meaning.</summary>
/// <param name="Similarity">Cosine similarity between the prompt and the rule's trigger.</param>
/// <param name="Credit">
/// The similarity rescaled to 0–1 between the configured floor and full marks, which is what
/// ranking adds; 0 below the floor.
/// </param>
public readonly record struct SemanticMatch(double Similarity, double Credit);

/// <summary>Matches a prompt against rules by meaning, using stored vectors of their triggers.</summary>
public interface ISemanticIndex
{
    /// <summary>True when an embedding model is loaded.</summary>
    bool IsAvailable { get; }

    /// <summary>
    /// The rules among <paramref name="rules"/> that clear the similarity floor for
    /// <paramref name="text"/>, keyed by rule id. Rules with no stored vector, or a stale one, are
    /// embedded and stored first. Empty when no model is loaded.
    /// </summary>
    Task<IReadOnlyDictionary<int, SemanticMatch>> MatchAsync(
        string text,
        IReadOnlyCollection<RecallRule> rules,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Default <see cref="ISemanticIndex"/>. Vectors live in SQLite next to the rules and are compared
/// in memory: a rule store holds hundreds of rules, not millions, so an exact scan over unit
/// vectors takes well under a millisecond and needs no vector index.
///
/// Only the trigger is embedded. A trigger says when a rule applies in a short phrase, which is
/// what a prompt is compared with; embedding the whole rule text dilutes it, and on real rules it
/// put the wrong rule first more often.
/// </summary>
public sealed class SemanticIndex : ISemanticIndex
{
    private static readonly IReadOnlyDictionary<int, SemanticMatch> None = new Dictionary<int, SemanticMatch>();

    private readonly IEmbeddingProvider _embeddings;
    private readonly IRuleEmbeddingRepository _store;
    private readonly AgentRecallOptions _options;

    public SemanticIndex(IEmbeddingProvider embeddings, IRuleEmbeddingRepository store, AgentRecallOptions options)
    {
        _embeddings = embeddings ?? throw new ArgumentNullException(nameof(embeddings));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public bool IsAvailable => _embeddings.IsAvailable;

    public async Task<IReadOnlyDictionary<int, SemanticMatch>> MatchAsync(
        string text,
        IReadOnlyCollection<RecallRule> rules,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rules);
        if (!IsAvailable || string.IsNullOrWhiteSpace(text) || rules.Count == 0)
        {
            return None;
        }

        var vectors = await VectorsAsync(rules, cancellationToken).ConfigureAwait(false);
        var query = await _embeddings.EmbedAsync(text, cancellationToken).ConfigureAwait(false);

        var floor = _options.EmbeddingSimilarityFloor;
        var span = Math.Max(1e-6, _options.EmbeddingSimilarityFull - floor);
        var matches = new Dictionary<int, SemanticMatch>();
        foreach (var (ruleId, vector) in vectors)
        {
            var similarity = Dot(query, vector);
            if (similarity > floor)
            {
                matches[ruleId] = new SemanticMatch(similarity, Math.Min(1.0, (similarity - floor) / span));
            }
        }

        return matches;
    }

    /// <summary>The text embedded for a rule: its trigger, or its rule text when it has none.</summary>
    public static string EmbeddedText(RecallRule rule) =>
        string.IsNullOrWhiteSpace(rule.Trigger) ? rule.RuleText : rule.Trigger;

    private async Task<Dictionary<int, float[]>> VectorsAsync(
        IReadOnlyCollection<RecallRule> rules,
        CancellationToken cancellationToken)
    {
        var model = _embeddings.ModelId;
        var stored = (await _store.ListForModelAsync(model, cancellationToken).ConfigureAwait(false))
            .ToDictionary(e => e.RuleId);

        var vectors = new Dictionary<int, float[]>(rules.Count);
        var fresh = new List<RuleEmbedding>();
        foreach (var rule in rules)
        {
            var text = EmbeddedText(rule);
            var hash = Hash(text);
            if (stored.TryGetValue(rule.Id, out var kept) && kept.TextHash == hash && kept.Vector.Length > 0)
            {
                vectors[rule.Id] = kept.Vector;
                continue;
            }

            var vector = await _embeddings.EmbedAsync(text, cancellationToken).ConfigureAwait(false);
            vectors[rule.Id] = vector;
            fresh.Add(new RuleEmbedding { RuleId = rule.Id, Model = model, TextHash = hash, Vector = vector });
        }

        if (fresh.Count > 0)
        {
            await _store.SaveAsync(fresh, cancellationToken).ConfigureAwait(false);
        }

        return vectors;
    }

    private static double Dot(float[] a, float[] b)
    {
        var length = Math.Min(a.Length, b.Length);
        double sum = 0;
        for (var i = 0; i < length; i++)
        {
            sum += a[i] * b[i];
        }

        return sum;
    }

    private static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
