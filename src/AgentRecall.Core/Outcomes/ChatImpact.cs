using AgentRecall.Core.Domain;
using AgentRecall.Core.Text;

namespace AgentRecall.Core.Outcomes;

/// <summary>
/// What AgentRecall has done for one chat so far: how many distinct rules went into its context,
/// and how many of them the agent reported as useful (the user accepted the work they guided) or
/// as unused. Built from the retrievals and outcomes already recorded, so it adds no bookkeeping.
/// </summary>
public sealed record ChatImpact(int Prompts, int Injected, int Useful, int Unused)
{
    /// <summary>Totals for <paramref name="sessionId"/> from the recorded retrievals and outcomes.</summary>
    public static ChatImpact For(
        string sessionId,
        int prompts,
        IEnumerable<RetrievalRecord> retrievals,
        IEnumerable<RuleOutcome> outcomes)
    {
        var inChat = retrievals
            .Where(r => string.Equals(r.SessionId, sessionId, StringComparison.Ordinal))
            .ToList();
        var retrievalIds = inChat.Select(r => r.RetrievalId).ToHashSet(StringComparer.Ordinal);
        var injected = inChat.SelectMany(r => IdList.Parse(r.RuleIds)).ToHashSet();

        var answered = outcomes
            .Where(o => o.RetrievalId is { } id && retrievalIds.Contains(id) && injected.Contains(o.RuleId))
            .ToList();
        var useful = answered.Where(o => o.Type == OutcomeType.UserAccepted).Select(o => o.RuleId).ToHashSet();

        // A rule reported useful once has earned its place in this chat; a later "unused" for it
        // does not take that back.
        var unused = answered
            .Where(o => o.Type == OutcomeType.RuleIgnored && !useful.Contains(o.RuleId))
            .Select(o => o.RuleId)
            .Distinct()
            .Count();

        return new ChatImpact(prompts, injected.Count, useful.Count, unused);
    }

    /// <summary>True when the chat has reached a multiple of <paramref name="every"/> prompts.</summary>
    public static bool IsDue(int prompts, int every) => every > 0 && prompts > 0 && prompts % every == 0;

    /// <summary>A small framed box for the user, e.g. after the fifth prompt of a chat.</summary>
    public string RenderBox()
    {
        string[] lines =
        [
            $"AgentRecall · this chat, {Prompts} {Plural.Of(Prompts, "message")}",
            $"{Injected} {Plural.Of(Injected, "rule")} injected into context",
            $"{Useful} useful · {Unused} unused · {Math.Max(0, Injected - Useful - Unused)} not rated",
        ];

        var width = lines.Max(l => l.Length);
        var rule = new string('─', width + 2);
        return string.Join('\n',
            [$"╭{rule}╮", .. lines.Select(l => $"│ {l.PadRight(width)} │"), $"╰{rule}╯"]);
    }
}
