using AgentRecall.Core.Abstractions;
using AgentRecall.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace AgentRecall.Infrastructure.Persistence.Repositories;

public sealed class RuleEmbeddingRepository : EfRepository<RuleEmbedding>, IRuleEmbeddingRepository
{
    public RuleEmbeddingRepository(AgentRecallDbContext db) : base(db)
    {
    }

    public async Task<IReadOnlyList<RuleEmbedding>> ListForModelAsync(string model, CancellationToken cancellationToken = default) =>
        await Db.RuleEmbeddings.AsNoTracking()
            .Where(e => e.Model == model)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

    public async Task SaveAsync(IReadOnlyCollection<RuleEmbedding> embeddings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(embeddings);
        foreach (var embedding in embeddings)
        {
            OnAdding(embedding);

            // Replace in one statement; insert only when there was nothing to replace.
            var replaced = await Db.RuleEmbeddings
                .Where(e => e.RuleId == embedding.RuleId && e.Model == embedding.Model)
                .ExecuteUpdateAsync(
                    set => set
                        .SetProperty(e => e.TextHash, embedding.TextHash)
                        .SetProperty(e => e.Vector, embedding.Vector)
                        .SetProperty(e => e.CreatedAt, embedding.CreatedAt),
                    cancellationToken)
                .ConfigureAwait(false);
            if (replaced > 0)
            {
                continue;
            }

            try
            {
                Db.RuleEmbeddings.Add(embedding);
                await Db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (DbUpdateException)
            {
                // Another hook process stored this rule's vector first; it is the same vector.
            }
            finally
            {
                Db.ChangeTracker.Clear();
            }
        }
    }

    protected override void OnAdding(RuleEmbedding entity)
    {
        if (entity.CreatedAt == default)
        {
            entity.CreatedAt = DateTimeOffset.UtcNow;
        }
    }
}
