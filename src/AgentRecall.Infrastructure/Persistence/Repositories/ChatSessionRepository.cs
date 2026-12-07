using AgentRecall.Core.Abstractions;
using AgentRecall.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace AgentRecall.Infrastructure.Persistence.Repositories;

public sealed class ChatSessionRepository : EfRepository<ChatSession>, IChatSessionRepository
{
    public ChatSessionRepository(AgentRecallDbContext db) : base(db)
    {
    }

    public async Task<int> CountPromptAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        // One statement, so two hook processes for the same chat cannot both read N and write N+1.
        var updated = await Db.ChatSessions
            .Where(s => s.SessionId == sessionId)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(s => s.PromptCount, s => s.PromptCount + 1)
                    .SetProperty(s => s.UpdatedAt, DateTimeOffset.UtcNow),
                cancellationToken)
            .ConfigureAwait(false);

        if (updated == 0)
        {
            try
            {
                await AddAsync(new ChatSession { SessionId = sessionId, PromptCount = 1 }, cancellationToken)
                    .ConfigureAwait(false);
                return 1;
            }
            catch (DbUpdateException)
            {
                // Another process created the row first; count this prompt on top of it.
                Db.ChangeTracker.Clear();
                return await CountPromptAsync(sessionId, cancellationToken).ConfigureAwait(false);
            }
        }

        return await Db.ChatSessions
            .Where(s => s.SessionId == sessionId)
            .Select(s => s.PromptCount)
            .FirstAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<bool> RecordSharedModelAsync(string sessionId, bool reached, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var chat = await Db.ChatSessions.FirstOrDefaultAsync(s => s.SessionId == sessionId, cancellationToken)
            .ConfigureAwait(false);
        if (chat is null)
        {
            return false;
        }

        var report = !reached && chat.SharedModelSeen && !chat.SharedModelLossReported;
        if (reached)
        {
            chat.SharedModelSeen = true;
            chat.SharedModelLossReported = false;
        }
        else if (report)
        {
            chat.SharedModelLossReported = true;
        }

        OnUpdating(chat);
        await Db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return report;
    }

    protected override void OnUpdating(ChatSession entity) => entity.UpdatedAt = DateTimeOffset.UtcNow;

    protected override void OnAdding(ChatSession entity)
    {
        var now = DateTimeOffset.UtcNow;
        if (entity.CreatedAt == default)
        {
            entity.CreatedAt = now;
        }

        entity.UpdatedAt = now;
    }
}
