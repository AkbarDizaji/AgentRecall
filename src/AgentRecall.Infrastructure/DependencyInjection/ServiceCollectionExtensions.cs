using AgentRecall.Core.Abstractions;
using AgentRecall.Core.Capture;
using AgentRecall.Core.Compression;
using AgentRecall.Core.Conflicts;
using AgentRecall.Core.Configuration;
using AgentRecall.Core.Dna;
using AgentRecall.Core.Context;
using AgentRecall.Core.Extraction;
using AgentRecall.Core.Finalization;
using AgentRecall.Core.Lifecycle;
using AgentRecall.Core.Memory;
using AgentRecall.Core.Mining;
using AgentRecall.Core.Outcomes;
using AgentRecall.Core.Policy;
using AgentRecall.Core.Reporting;
using AgentRecall.Core.Search;
using AgentRecall.Core.Services;
using AgentRecall.Infrastructure.Embeddings;
using AgentRecall.Infrastructure.Persistence;
using AgentRecall.Infrastructure.Persistence.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AgentRecall.Infrastructure.DependencyInjection;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// How long a database command waits on a locked SQLite file before giving up. Generous
    /// because contention is brief (small local writes) and a dropped write loses recall.
    /// </summary>
    internal const int SqliteBusyTimeoutSeconds = 30;

    /// <summary>
    /// Registers the AgentRecall SQLite context, repositories, and database
    /// initializer. Assumes <see cref="AgentRecallOptions"/> is already registered.
    /// </summary>
    public static IServiceCollection AddAgentRecallPersistence(this IServiceCollection services)
    {
        services.AddDbContext<AgentRecallDbContext>((provider, builder) =>
        {
            var options = provider.GetRequiredService<AgentRecallOptions>();

            // AgentRecall runs as several short-lived processes (the MCP server plus one process
            // per hook fire) against one local SQLite file. The PreToolUse hook writes on every
            // file-mutating tool call, so concurrent writers are routine. A command timeout makes
            // Microsoft.Data.Sqlite wait-and-retry on a locked database instead of failing
            // immediately with SQLITE_BUSY (WAL, enabled at initialization, lets reads proceed
            // during a write). Without this, a contended write silently drops recall.
            var connectionString = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = options.DatabasePath,
                DefaultTimeout = SqliteBusyTimeoutSeconds,
            }.ToString();

            builder.UseSqlite(connectionString, sqlite => sqlite.CommandTimeout(SqliteBusyTimeoutSeconds));
        });

        services.AddScoped<IRecallRuleRepository, RecallRuleRepository>();
        services.AddScoped<IRecallEventRepository, RecallEventRepository>();
        services.AddScoped<IRecallScopeRepository, RecallScopeRepository>();
        services.AddScoped<IRetrievalRecordRepository, RetrievalRecordRepository>();
        services.AddScoped<IRuleOutcomeRepository, RuleOutcomeRepository>();
        services.AddScoped<IGlossaryTermRepository, GlossaryTermRepository>();
        services.AddScoped<IChatSessionRepository, ChatSessionRepository>();
        services.AddScoped<IRuleEmbeddingRepository, RuleEmbeddingRepository>();
        services.AddScoped<ILessonCandidateRepository, LessonCandidateRepository>();
        services.AddScoped<IRuleLifecycleRecommendationRepository, RuleLifecycleRecommendationRepository>();
        services.AddScoped<ITurnFinalizationRepository, TurnFinalizationRepository>();
        services.AddScoped<ITurnJudgmentRequestRepository, TurnJudgmentRequestRepository>();
        services.AddScoped<IAgentRecallActivityRepository, AgentRecallActivityRepository>();
        services.AddScoped<ICareerImpactCandidateRepository, CareerImpactCandidateRepository>();
        services.AddScoped<IDocOpportunityCandidateRepository, DocOpportunityCandidateRepository>();
        services.AddScoped<IDatabaseInitializer, DatabaseInitializer>();
        // Atomic multi-step writes over the scoped DbContext.
        services.AddScoped<ITransactionRunner, EfTransactionRunner>();

        // Feedback capture and rule extraction.
        services.AddSingleton<IRecallRuleQualityValidator, RecallRuleQualityValidator>();
        services.AddSingleton<IRecallExtractor, RuleBasedRecallExtractor>();
        // "Lessons, not facts": screen candidates before storing them as rules.
        services.AddSingleton<IMemoryWorthinessClassifier, MemoryWorthinessClassifier>();
        // The deterministic final step: auto-capture, suggest, or skip — inside AgentRecall.
        services.AddSingleton<ICaptureDecisionPolicy, CaptureDecisionPolicy>();
        // Outcome-aware adjustment: raises or lowers the decision on observed-failure
        // evidence, so worthiness depends on what produced the candidate, not just its text.
        services.AddSingleton<IAdaptiveWorthinessPolicy, AdaptiveWorthinessPolicy>();
        services.AddScoped<IFeedbackService, FeedbackService>();

        // Retrieval. The local embedding model adds matching by meaning when its files are present;
        // without them it reports itself unavailable and search stays keyword-only.
        // Hooks borrow the model an MCP server already loaded; the MCP server hosts the local one.
        services.AddSingleton<OnnxEmbeddingProvider>();
        services.AddSingleton<IEmbeddingProvider>(sp => new SharedEmbeddingProvider(
            sp.GetRequiredService<OnnxEmbeddingProvider>(), sp.GetRequiredService<AgentRecallOptions>()));
        services.AddScoped<ISemanticIndex, SemanticIndex>();
        services.AddScoped<IRecallSearchService, KeywordRecallSearchService>();

        // Lifecycle, versioning, and failure ingestion.
        services.AddScoped<IRuleLifecycleService, RuleLifecycleService>();
        services.AddScoped<IPendingCaptureApprovalService, PendingCaptureApprovalService>();
        services.AddScoped<ILogImportService, LogImportService>();
        services.AddScoped<IPullRequestImportService, PullRequestImportService>();

        // Conflict resolution across matching rules.
        services.AddScoped<IPolicyEngine, PolicyEngine>();

        // Smart context injection: relevance-ranked rule retrieval for a task.
        services.AddSingleton<IConceptExpander, DomainConceptExpander>();
        services.AddScoped<IContextInjectionService, ContextInjectionService>();
        services.AddScoped<Core.Concepts.KnowledgePlacement>();

        // Memory compression: dedupe and distil rules into canonical guidance.
        services.AddSingleton<ICanonicalRuleGenerator, DeterministicCanonicalRuleGenerator>();
        services.AddScoped<IMemoryCompressionService, MemoryCompressionService>();

        // Proactive memory helpers.
        services.AddSingleton<IFeedbackCandidateAnalyzer, FeedbackCandidateAnalyzer>();

        // Turn finalizer: the canonical capture path for a completed turn. The semantic capture
        // judge decides what to remember; AgentRecall validates the verdict and persists it. The
        // default judge is host-supplied (the session model produces the verdict on the payload);
        // when unavailable the turn is skipped — never a keyword-driven fallback.
        services.AddSingleton<ITurnCandidateExtractor, TurnCandidateExtractor>();
        services.AddSingleton<ICaptureJudge, HostSuppliedCaptureJudge>();
        services.AddScoped<ITurnFinalizer, TurnFinalizer>();

        // Enforced judgment: the Stop hook declines to finish a substantive turn nobody judged and
        // asks the session model — the judge — to submit its verdict. The gate records the ask and
        // finalizes from the answer; it never decides what to remember and never blocks twice.
        services.AddScoped<ITurnJudgmentGate, TurnJudgmentGate>();

        // Document-opportunity judge: same host-supplied-verdict architecture as the capture
        // judge above, scoped to a narrower question (offer a document, or skip). AgentRecall
        // never writes a file on its own — offering only surfaces a turn-summary pointer.
        services.AddSingleton<IDocOpportunityJudge, HostSuppliedDocOpportunityJudge>();

        // Conflict detection and explainable, deterministic resolution.
        services.AddSingleton<IRuleConflictDetector, RuleConflictDetector>();
        services.AddSingleton<IRuleResolutionService, RuleResolutionService>();

        // Outcome-based learning: move rule confidence on real evidence.
        services.AddScoped<IOutcomeTrackingService, OutcomeTrackingService>();
        services.AddScoped<ITurnOutcomeReporter, TurnOutcomeReporter>();

        // Lesson mining: propose new lesson candidates from repeated historical signals.
        services.AddScoped<ILessonMiningService, LessonMiningService>();

        // Automatic rule lifecycle management: advisory promote/archive/supersede/review.
        services.AddScoped<IRuleLifecycleRecommendationService, RuleLifecycleRecommendationService>();

        // Learning reports: local-only analytics over rules and the event ledger.
        services.AddScoped<ILearningReportService, LearningReportService>();

        // Activity notices: the human-visible ledger of what AgentRecall did.
        services.AddScoped<Core.Activity.IActivityRecorder, Core.Activity.ActivityRecorder>();

        // Turn memory summary: aggregate one turn's recorded activity into a single view.
        services.AddScoped<Core.Summary.ITurnSummaryService, Core.Summary.TurnSummaryService>();

        // Project DNA: distil the corpus into an onboarding-ready personality summary.
        services.AddScoped<IProjectDnaService, ProjectDnaService>();

        // Seed packs: opt-in curated starter rules, and their passive confidence evolution.
        services.AddScoped<Core.Seeds.ISeedPackService, Core.Seeds.SeedPackService>();
        services.AddScoped<Core.Seeds.ISeedConfidenceService, Core.Seeds.SeedConfidenceService>();

        // Career impact: opt-in, deterministic end-of-turn detector and its on-demand
        // journal. The detector is pure; the service persists significant candidates.
        services.AddSingleton<Core.CareerImpact.CareerImpactDetector>();
        services.AddScoped<Core.CareerImpact.ICareerImpactService, Core.CareerImpact.CareerImpactService>();

        // Document opportunity: opt-in, host-judged end-of-turn suggestion to generate a
        // durable document (incident/RFC/proposal/ADR/postmortem/runbook). The service persists
        // offered candidates; the file itself is only written later via `document write`.
        services.AddScoped<Core.DocOpportunity.IDocOpportunityService, Core.DocOpportunity.DocOpportunityService>();

        return services;
    }
}
