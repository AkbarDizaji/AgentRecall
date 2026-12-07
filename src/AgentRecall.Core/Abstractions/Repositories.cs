using AgentRecall.Core.Domain;

namespace AgentRecall.Core.Abstractions;

/// <summary>
/// A database-side filter for rules, so callers don't load the whole table and filter
/// in memory. Every set field is applied as a WHERE clause at the DB layer.
/// </summary>
public sealed record RuleQuery
{
    /// <summary>Match only this scope level when set.</summary>
    public ScopeLevel? ScopeLevel { get; init; }

    /// <summary>
    /// Match this scope value (case-insensitive) when non-null. An empty string matches
    /// the global/empty scope; <c>null</c> means "any scope value".
    /// </summary>
    public string? ScopeValue { get; init; }

    /// <summary>Include only rules whose status is in this set, when provided.</summary>
    public IReadOnlyCollection<RuleStatus>? Statuses { get; init; }

    /// <summary>Exclude rules whose status is in this set, when provided.</summary>
    public IReadOnlyCollection<RuleStatus>? ExcludeStatuses { get; init; }

    /// <summary>Match only rules with this deprecated flag when set.</summary>
    public bool? Deprecated { get; init; }
}

/// <summary>Persistence for <see cref="RecallRule"/>.</summary>
public interface IRecallRuleRepository : IRepository<RecallRule>
{
    /// <summary>
    /// Returns rules matching <paramref name="query"/>, filtered at the database layer
    /// (scope, status, deprecation) rather than by loading the full table into memory.
    /// </summary>
    Task<IReadOnlyList<RecallRule>> QueryAsync(RuleQuery query, CancellationToken cancellationToken = default);
}

/// <summary>Persistence for <see cref="RecallEvent"/>.</summary>
public interface IRecallEventRepository : IRepository<RecallEvent>
{
}

/// <summary>Persistence for <see cref="RecallScope"/>.</summary>
public interface IRecallScopeRepository : IRepository<RecallScope>
{
}

/// <summary>Persistence for <see cref="RetrievalRecord"/>.</summary>
public interface IRetrievalRecordRepository : IRepository<RetrievalRecord>
{
}

/// <summary>Persistence for <see cref="RuleEmbedding"/>.</summary>
public interface IRuleEmbeddingRepository : IRepository<RuleEmbedding>
{
    /// <summary>The stored vectors made by <paramref name="model"/>.</summary>
    Task<IReadOnlyList<RuleEmbedding>> ListForModelAsync(string model, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores each vector, replacing the one already kept for the same rule and model. Another
    /// process storing the same vector first is not an error.
    /// </summary>
    Task SaveAsync(IReadOnlyCollection<RuleEmbedding> embeddings, CancellationToken cancellationToken = default);
}

/// <summary>Persistence for <see cref="ChatSession"/>.</summary>
public interface IChatSessionRepository : IRepository<ChatSession>
{
    /// <summary>Counts one more prompt for <paramref name="sessionId"/> and returns the new total.</summary>
    Task<int> CountPromptAsync(string sessionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records whether this prompt reached the shared model server, and returns true exactly when
    /// the user should now be told it is gone: it served this chat before, it does not now, and the
    /// user has not been told yet.
    /// </summary>
    Task<bool> RecordSharedModelAsync(string sessionId, bool reached, CancellationToken cancellationToken = default);
}

/// <summary>Persistence for <see cref="GlossaryTerm"/>.</summary>
public interface IGlossaryTermRepository : IRepository<GlossaryTerm>
{
    /// <summary>The entry for an already-normalized term, or null when there is none.</summary>
    Task<GlossaryTerm?> FindByTermAsync(string normalizedTerm, CancellationToken cancellationToken = default);
}

/// <summary>Persistence for <see cref="RuleOutcome"/>.</summary>
public interface IRuleOutcomeRepository : IRepository<RuleOutcome>
{
}

/// <summary>Persistence for <see cref="LessonCandidate"/>.</summary>
public interface ILessonCandidateRepository : IRepository<LessonCandidate>
{
}

/// <summary>Persistence for <see cref="RuleLifecycleRecommendation"/>.</summary>
public interface IRuleLifecycleRecommendationRepository : IRepository<RuleLifecycleRecommendation>
{
}

/// <summary>Persistence for <see cref="TurnFinalization"/>.</summary>
public interface ITurnFinalizationRepository : IRepository<TurnFinalization>
{
    /// <summary>
    /// The most recent finalization for <paramref name="turnId"/> that a semantic judge actually
    /// decided, or null when the turn has none. Used to recognise an already-judged turn without
    /// relying on the content hash, which shifts once a blocked turn resumes and the assistant
    /// says more.
    /// </summary>
    Task<TurnFinalization?> FindJudgedByTurnAsync(string turnId, CancellationToken cancellationToken = default);
}

/// <summary>Persistence for <see cref="TurnJudgmentRequest"/>.</summary>
public interface ITurnJudgmentRequestRepository : IRepository<TurnJudgmentRequest>
{
    /// <summary>
    /// The outstanding request for a chat/directory, newest first, or null when nothing is
    /// awaiting a verdict. <paramref name="sessionId"/> is the primary key when the host supplies
    /// one; <paramref name="cwd"/> is the fallback. Both null means "the newest outstanding
    /// request anywhere", which is correct for a single-session machine and harmless otherwise
    /// (the request also carries its own turn text, so a mismatch cannot rewrite another turn).
    /// </summary>
    Task<TurnJudgmentRequest?> FindOutstandingAsync(
        string? sessionId, string? cwd, CancellationToken cancellationToken = default);

    /// <summary>The most recent request for a turn correlation id, whatever its status.</summary>
    Task<TurnJudgmentRequest?> FindByTurnAsync(string turnId, CancellationToken cancellationToken = default);
}

/// <summary>Persistence for <see cref="CareerImpactCandidate"/>.</summary>
public interface ICareerImpactCandidateRepository : IRepository<CareerImpactCandidate>
{
    /// <summary>The most recently detected candidate, or null when none exist.</summary>
    Task<CareerImpactCandidate?> GetLatestAsync(CancellationToken cancellationToken = default);

    /// <summary>The candidate with the given operation hash, or null when none matches.</summary>
    Task<CareerImpactCandidate?> FindByOperationHashAsync(string operationHash, CancellationToken cancellationToken = default);

    /// <summary>The most recent candidate for a turn, or null when none matches.</summary>
    Task<CareerImpactCandidate?> FindByTurnAsync(string turnId, CancellationToken cancellationToken = default);
}

/// <summary>Persistence for <see cref="DocOpportunityCandidate"/>.</summary>
public interface IDocOpportunityCandidateRepository : IRepository<DocOpportunityCandidate>
{
    /// <summary>The most recently offered candidate, or null when none exist.</summary>
    Task<DocOpportunityCandidate?> GetLatestAsync(CancellationToken cancellationToken = default);

    /// <summary>The candidate with the given operation hash, or null when none matches.</summary>
    Task<DocOpportunityCandidate?> FindByOperationHashAsync(string operationHash, CancellationToken cancellationToken = default);

    /// <summary>The most recent candidate for a turn, or null when none matches.</summary>
    Task<DocOpportunityCandidate?> FindByTurnAsync(string turnId, CancellationToken cancellationToken = default);
}

/// <summary>Persistence for <see cref="AgentRecallActivity"/>.</summary>
public interface IAgentRecallActivityRepository : IRepository<AgentRecallActivity>
{
    /// <summary>The most recently recorded activity, or null when none exist.</summary>
    Task<AgentRecallActivity?> GetLatestAsync(CancellationToken cancellationToken = default);

    /// <summary>The most recent activities, newest first, capped at <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<AgentRecallActivity>> ListRecentAsync(int limit, CancellationToken cancellationToken = default);

    /// <summary>All activities recorded for a given turn correlation id, newest first.</summary>
    Task<IReadOnlyList<AgentRecallActivity>> ListByTurnAsync(string turnId, CancellationToken cancellationToken = default);

    /// <summary>The activity with the given operation hash, or null when none matches.</summary>
    Task<AgentRecallActivity?> FindByOperationHashAsync(string operationHash, CancellationToken cancellationToken = default);
}
