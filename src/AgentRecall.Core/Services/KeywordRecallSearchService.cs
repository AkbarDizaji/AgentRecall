using AgentRecall.Core.Abstractions;
using AgentRecall.Core.Domain;
using AgentRecall.Core.Search;
using AgentRecall.Core.Text;

namespace AgentRecall.Core.Services;

/// <summary>
/// Keyword-based <see cref="IRecallSearchService"/> with a hybrid-ready ranking
/// pipeline. Relevance is computed from term matches across the rule's text
/// fields; the final score blends relevance with status and confidence.
///
/// When the local embedding model is loaded, closeness in meaning from
/// <see cref="ISemanticIndex"/> is blended into relevance, so a query can find a rule it shares
/// no words with, including one in another language. Without the model, ranking is keyword-only.
/// No external service is contacted either way.
/// </summary>
public sealed class KeywordRecallSearchService : IRecallSearchService
{
    // Field weights for keyword relevance (more discriminating fields weigh more).
    private static readonly (Func<RecallRule, string> Select, double Weight)[] Fields =
    [
        (r => r.Trigger, 3.0),
        (r => r.Tags, 3.0),
        (r => r.RuleText, 2.0),
        (r => r.Mistake, 1.5),
        (r => r.TechnicalContext, 1.0),
    ];

    // Statuses never surfaced by search — the shared dead set (Superseded, Retired,
    // Archived), so search agrees with dedup, the policy engine, and context injection.
    private static readonly IReadOnlyCollection<RuleStatus> Excluded = RuleStatusSets.Inactive;

    // Composite-score weights.
    private const double RelevanceWeight = 1.0;
    private const double StatusWeight = 0.3;
    private const double ConfidenceWeight = 0.2;

    // Score penalty for built-in seed rules so a learned rule of equal relevance ranks
    // above generic starter guidance. Seeds still appear in results, just lower.
    private const double SeedPenalty = 0.15;

    // Share of the weaker relevance signal added when keyword and meaning agree.
    private const double AgreementBonus = 0.25;

    // Common function words dropped from queries so matches must land on content
    // words. Without this, a query and an unrelated rule can "match" purely on a
    // word like "in" or "the".
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "the", "a", "an", "and", "or", "but", "if", "then", "else", "of", "to", "in",
        "on", "at", "by", "for", "with", "from", "into", "onto", "as", "is", "are",
        "was", "were", "be", "been", "being", "it", "its", "this", "that", "these",
        "those", "i", "you", "we", "they", "he", "she", "me", "my", "your", "our",
        "their", "do", "does", "did", "done", "can", "could", "should", "would",
        "will", "shall", "may", "might", "must", "what", "which", "who", "whom",
        "how", "when", "where", "why", "not", "no", "yes", "so", "than", "too",
        "very", "just", "about", "up", "out",
    };

    private readonly IRecallRuleRepository _rules;
    private readonly ISemanticIndex _semantic;
    private readonly IGlossaryTermRepository _glossary;

    public KeywordRecallSearchService(
        IRecallRuleRepository rules,
        ISemanticIndex semantic,
        IGlossaryTermRepository glossary)
    {
        _rules = rules ?? throw new ArgumentNullException(nameof(rules));
        _semantic = semantic ?? throw new ArgumentNullException(nameof(semantic));
        _glossary = glossary ?? throw new ArgumentNullException(nameof(glossary));
    }

    public async Task<IReadOnlyList<SearchResult>> SearchAsync(
        string query,
        SearchOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new SearchOptions();

        // A query in the user's own words searches the English terms the glossary maps them
        // to, since rules are written in English.
        var glossary = await _glossary.ListAsync(cancellationToken).ConfigureAwait(false);
        var terms = Tokenize(Glossary.Translate(query, glossary));
        if (terms.Count == 0 && !_semantic.IsAvailable)
        {
            return [];
        }

        // Scope and excluded-status filtering runs in the database so search never loads
        // the full rule table; only term scoring stays in memory.
        var candidates = await _rules.QueryAsync(new RuleQuery
        {
            ScopeLevel = options.ScopeLevel,
            ScopeValue = string.IsNullOrWhiteSpace(options.ScopeValue) ? null : options.ScopeValue,
            ExcludeStatuses = Excluded,
        }, cancellationToken).ConfigureAwait(false);

        // Closeness in meaning; empty when no embedding model is loaded.
        var meaning = await _semantic.MatchAsync(query, candidates, cancellationToken).ConfigureAwait(false);

        var results = new List<SearchResult>();
        foreach (var rule in candidates)
        {
            var relevance = ComputeRelevance(rule, terms, meaning);
            if (relevance < options.MinRelevance)
            {
                continue;
            }

            var score =
                relevance * RelevanceWeight +
                StatusScore(rule.Status) * StatusWeight +
                Math.Clamp(rule.Confidence, 0.0, 1.0) * ConfidenceWeight -
                (rule.Source == RuleSource.BuiltInSeed ? SeedPenalty : 0.0);

            results.Add(new SearchResult { Rule = rule, Score = score, Relevance = relevance });
        }

        return results
            .OrderByDescending(r => r.Score)
            .ThenByDescending(r => r.Rule.Confidence)
            .ThenByDescending(r => r.Rule.UpdatedAt)
            .Take(options.Limit)
            .ToList();
    }

    /// <summary>
    /// Relevance of a rule to the query, 0.0–1.0. Keyword coverage is the base; when the rule is
    /// close in meaning to the query, that is blended in (hybrid search).
    /// </summary>
    private double ComputeRelevance(
        RecallRule rule,
        IReadOnlyList<string> terms,
        IReadOnlyDictionary<int, SemanticMatch> meaning)
    {
        var keyword = terms.Count == 0 ? 0 : KeywordRelevance(rule, terms);
        if (!_semantic.IsAvailable)
        {
            return keyword;
        }

        var semantic = meaning.TryGetValue(rule.Id, out var match) ? match.Credit : 0;

        // The stronger signal counts in full, so a rule found only by meaning (a Persian query,
        // an English rule) is not marked down for sharing no words; agreement adds a little.
        return Math.Min(1.0, Math.Max(keyword, semantic) + AgreementBonus * Math.Min(keyword, semantic));
    }

    private static double KeywordRelevance(RecallRule rule, IReadOnlyList<string> terms)
    {
        var matchedTerms = 0;
        double weighted = 0;

        // Token counts per weighted field. Matching whole tokens (rather than
        // substrings) prevents short terms like "in" from matching inside
        // unrelated words such as "domain" or "instead".
        var fieldTokens = Fields
            .Select(f => (Counts: TokenCounts(f.Select(rule)), f.Weight))
            .ToArray();

        foreach (var term in terms)
        {
            double termScore = 0;
            foreach (var (counts, weight) in fieldTokens)
            {
                if (counts.TryGetValue(term, out var occurrences))
                {
                    termScore += occurrences * weight;
                }
            }

            if (termScore > 0)
            {
                matchedTerms++;
                weighted += termScore;
            }
        }

        if (matchedTerms == 0)
        {
            return 0;
        }

        // Coverage dominates; a small density bonus breaks ties between rules
        // that match the same fraction of terms.
        var coverage = (double)matchedTerms / terms.Count;
        var densityBonus = Math.Min(weighted, 20.0) / 20.0 * 0.1;
        return Math.Min(1.0, coverage + densityBonus);
    }

    /// <summary>Ranking weight per status; higher surfaces first.</summary>
    private static double StatusScore(RuleStatus status) => status switch
    {
        RuleStatus.Promoted => 1.0,
        RuleStatus.Active => 0.85,
        RuleStatus.Pending => 0.5,
        RuleStatus.Draft => 0.3,
        RuleStatus.Retired => 0.1,
        _ => 0.0,
    };

    /// <summary>
    /// Distinct content query tokens (length >= 2, stop words removed), in
    /// first-seen order. If the query is made up entirely of stop words, falls
    /// back to the unfiltered tokens so the query still does something.
    /// </summary>
    private static List<string> Tokenize(string text)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var all = new List<string>();
        var content = new List<string>();
        foreach (var token in EnumerateTokens(text))
        {
            if (seen.Add(token))
            {
                all.Add(token);
                if (!StopWords.Contains(token))
                {
                    content.Add(token);
                }
            }
        }

        return content.Count > 0 ? content : all;
    }

    /// <summary>Occurrence count per token within a single field's text.</summary>
    private static Dictionary<string, int> TokenCounts(string text)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var token in EnumerateTokens(text))
        {
            counts[token] = counts.GetValueOrDefault(token) + 1;
        }

        return counts;
    }

    /// <summary>
    /// Splits text on any non-alphanumeric boundary and lowercases each token,
    /// so "console.writeline" yields "console" and "writeline". Single-character
    /// tokens are dropped. Used for both queries and rule fields so they match
    /// on whole words.
    /// </summary>
    private static IEnumerable<string> EnumerateTokens(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            yield break;
        }

        var builder = new System.Text.StringBuilder();
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                builder.Append(char.ToLowerInvariant(ch));
            }
            else if (builder.Length > 0)
            {
                if (builder.Length >= 2)
                {
                    yield return builder.ToString();
                }

                builder.Clear();
            }
        }

        if (builder.Length >= 2)
        {
            yield return builder.ToString();
        }
    }
}
