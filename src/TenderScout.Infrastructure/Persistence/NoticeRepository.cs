using Microsoft.EntityFrameworkCore;
using Npgsql;
using TenderScout.Domain.Notices;

namespace TenderScout.Infrastructure.Persistence;

internal sealed class NoticeRepository(TenderScoutDbContext dbContext, TimeProvider timeProvider) : INoticeRepository
{
    public async Task<NoticeUpsertResult> UpsertAsync(Notice notice, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(notice);

        try
        {
            return await UpsertOnceAsync(notice, cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Another writer inserted the same publication number between our lookup and insert.
            // The row exists now, so a second pass updates it (or finds it identical).
            dbContext.ChangeTracker.Clear();
            return await UpsertOnceAsync(notice, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<NoticeUpsertResult> UpsertOnceAsync(Notice notice, CancellationToken cancellationToken)
    {
        var existing = await dbContext.Notices
            .SingleOrDefaultAsync(n => n.PublicationNumber == notice.PublicationNumber, cancellationToken)
            .ConfigureAwait(false);

        if (existing is null)
        {
            dbContext.Notices.Add(NoticeEntity.Create(notice, timeProvider.GetUtcNow()));
            await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return NoticeUpsertResult.Inserted;
        }

        existing.Apply(notice);
        if (!dbContext.ChangeTracker.HasChanges())
        {
            return NoticeUpsertResult.Unchanged;
        }

        var entry = dbContext.Entry(existing);
        var titleChanged = entry.Property(n => n.Title).IsModified;
        if (titleChanged)
        {
            existing.Embedding = null;
            existing.EmbeddingModel = null;
            // Write both NULLs even if the tracked row had no embedding at the time of the read.
            entry.Property(n => n.Embedding).IsModified = true;
            entry.Property(n => n.EmbeddingModel).IsModified = true;
        }

        if (titleChanged || entry.Property(n => n.ShortDescription).IsModified)
        {
            existing.DescriptionEmbedding = null;
            existing.DescriptionEmbeddingModel = null;
            entry.Property(n => n.DescriptionEmbedding).IsModified = true;
            entry.Property(n => n.DescriptionEmbeddingModel).IsModified = true;
        }

        existing.UpdatedAt = timeProvider.GetUtcNow();
        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return NoticeUpsertResult.Updated;
    }
}
