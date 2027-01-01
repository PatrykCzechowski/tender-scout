using Microsoft.EntityFrameworkCore;
using Pgvector;
using TenderScout.Domain.Notices;

namespace TenderScout.Infrastructure.Persistence;

public sealed class NoticeEmbeddingRepository(TenderScoutDbContext dbContext)
{
    public async Task<IReadOnlyList<NoticeToEmbed>> GetPendingAsync(
        string model,
        int limit,
        CancellationToken cancellationToken = default) =>
        await dbContext.Notices
            .AsNoTracking()
            .Where(n => !string.IsNullOrWhiteSpace(n.Title))
            .Where(n => n.Embedding == null || n.EmbeddingModel != model)
            .OrderBy(n => n.Id)
            .Take(limit)
            .Select(n => new NoticeToEmbed(n.Id, n.Title!))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

    /// <summary>Saves a batch and returns the number of updated rows. Missing notices and changed titles are skipped.</summary>
    public Task<int> SaveAsync(
        string model,
        IReadOnlyList<NoticeEmbedding> embeddings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(embeddings);
        if (embeddings.Count == 0)
        {
            return Task.FromResult(0);
        }

        return dbContext.Database.CreateExecutionStrategy().ExecuteAsync(
            ct => SaveOnceAsync(model, embeddings, ct),
            cancellationToken);
    }

    private async Task<int> SaveOnceAsync(
        string model,
        IReadOnlyList<NoticeEmbedding> embeddings,
        CancellationToken cancellationToken)
    {
        var saved = 0;
        var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (transaction.ConfigureAwait(false))
        {
            foreach (var embedding in embeddings)
            {
                var vector = new Vector(embedding.Vector);

                saved += await dbContext.Notices
                    .Where(n => n.Id == embedding.NoticeId && n.Title == embedding.SourceText)
                    .ExecuteUpdateAsync(
                        update => update
                            .SetProperty(n => n.Embedding, vector)
                            .SetProperty(n => n.EmbeddingModel, model),
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return saved;
    }
}
