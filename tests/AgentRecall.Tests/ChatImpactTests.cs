using AgentRecall.Core.Domain;
using AgentRecall.Core.Outcomes;

namespace AgentRecall.Tests;

public class ChatImpactTests
{
    private static RetrievalRecord Retrieval(string id, string session, string ruleIds) =>
        new() { RetrievalId = id, SessionId = session, RuleIds = ruleIds };

    private static RuleOutcome Outcome(int ruleId, string retrievalId, OutcomeType type) =>
        new() { RuleId = ruleId, RetrievalId = retrievalId, Type = type };

    [Fact]
    public void For_CountsDistinctRulesAndTheirOutcomes_InThisChatOnly()
    {
        RetrievalRecord[] retrievals =
        [
            Retrieval("r1", "chat", "1,2"),
            Retrieval("r2", "chat", "2,3"),
            Retrieval("r3", "other", "4"),
        ];
        RuleOutcome[] outcomes =
        [
            Outcome(1, "r1", OutcomeType.UserAccepted),
            Outcome(2, "r1", OutcomeType.RuleIgnored),
            Outcome(2, "r2", OutcomeType.UserAccepted),
            Outcome(3, "r2", OutcomeType.RuleIgnored),
            Outcome(4, "r3", OutcomeType.UserAccepted),
        ];

        var impact = ChatImpact.For("chat", 5, retrievals, outcomes);

        // Rule 2 was useful once, so its earlier "unused" does not count against it.
        Assert.Equal(new ChatImpact(5, 3, 2, 1), impact);
    }

    [Theory]
    [InlineData(5, 5, true)]
    [InlineData(10, 5, true)]
    [InlineData(4, 5, false)]
    [InlineData(0, 5, false)]
    [InlineData(5, 0, false)]
    public void IsDue_FiresOnMultiplesOfTheInterval(int prompts, int every, bool expected) =>
        Assert.Equal(expected, ChatImpact.IsDue(prompts, every));

    [Fact]
    public void RenderBox_FramesEveryLineToTheSameWidth()
    {
        var lines = new ChatImpact(5, 12, 4, 2).RenderBox().Split('\n');

        Assert.Equal(5, lines.Length);
        Assert.All(lines, l => Assert.Equal(lines[0].Length, l.Length));
        Assert.Contains("4 useful · 2 unused · 6 not rated", lines[3], StringComparison.Ordinal);
    }
}
