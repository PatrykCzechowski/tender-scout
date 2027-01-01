using Microsoft.EntityFrameworkCore;
using Pgvector;
using Pgvector.EntityFrameworkCore;
using TenderScout.Domain.Notices;

namespace TenderScout.Infrastructure.Persistence;

public sealed class NoticeEmbeddingRepository(TenderScoutDbContext dbContext)
{
    public const int DefaultSimilarLimit = 5;
    public const int MaxSimilarResults = 20;

    public Task<IReadOnlyList<NoticeToEmbed>> GetPendingAsync(
        string model,
        int limit,
        CancellationToken cancellationToken = default) =>
        GetPendingAfterAsync(model, limit, 0, cancellationToken);

    internal async Task<IReadOnlyList<NoticeToEmbed>> GetPendingAfterAsync(
        string model,
        int limit,
        long afterNoticeId,
        CancellationToken cancellationToken) =>
        await dbContext.Notices
            .AsNoTracking()
            .Where(n => n.Id > afterNoticeId)
            .Where(n => !string.IsNullOrWhiteSpace(n.Title))
            .Where(n => n.Embedding == null || n.EmbeddingModel != model)
            .OrderBy(n => n.Id)
            .Take(limit)
            .Select(n => new NoticeToEmbed(n.Id, n.Title!))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

    /// <summary>
    /// Finds the best publication of each similar procedure, excluding the source procedure. Publications
    /// without a procedure identifier are separate results. A missing source returns <see langword="null"/>.
    /// The source and matches are read by one statement, so they use the same snapshot of the stored titles.
    /// </summary>
    public async Task<SimilarNoticeSearchResult?> FindSimilarAsync(
        string publicationNumber,
        string model,
        int limit,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(publicationNumber);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, MaxSimilarResults);

        var source = dbContext.Notices.AsNoTracking()
            .Where(n => n.PublicationNumber == publicationNumber)
            .Select(n => new
            {
                n.Id,
                n.ProcedureId,
                n.Embedding,
                // A zero vector has undefined cosine distance, even when compared with itself.
                Ready = n.Embedding != null && n.EmbeddingModel == model && n.Embedding.CosineDistance(n.Embedding) <= 2,
            });

        return await source.Select(n => new SimilarNoticeSearchResult(
                n.Ready,
                dbContext.Notices.Where(candidate => n.Ready && candidate.Id != n.Id
                        && (n.ProcedureId == null || candidate.ProcedureId != n.ProcedureId)
                        && candidate.Embedding != null && candidate.EmbeddingModel == model)
                    .Select(candidate => new
                    {
                        candidate.Id,
                        candidate.ProcedureId,
                        candidate.PublicationNumber,
                        candidate.Title,
                        candidate.BuyerName,
                        candidate.MainCpvCode,
                        candidate.PublicationDate,
                        candidate.SubmissionDeadline,
                        candidate.Link,
                        Distance = candidate.Embedding!.CosineDistance(n.Embedding!),
                    })
                    // A zero vector has undefined cosine distance; PostgreSQL orders its NaN above 2.
                    .Where(match => match.Distance <= 2)
                    // Keep the closest publication of a known procedure before applying the overall limit.
                    .Where(match => match.ProcedureId == null || !dbContext.Notices
                        .Where(other => other.ProcedureId == match.ProcedureId && other.Id != match.Id
                            && other.Embedding != null && other.EmbeddingModel == model)
                        .Select(other => new { other.Id, Distance = other.Embedding!.CosineDistance(n.Embedding!) })
                        .Any(other => other.Distance < match.Distance
                            || (other.Distance == match.Distance && other.Id < match.Id)))
                    .OrderBy(match => match.Distance)
                    .ThenBy(match => match.Id)
                    .Take(limit)
                    .Select(match => new SimilarNotice(
                        match.PublicationNumber, match.Title, match.BuyerName, match.MainCpvCode, match.PublicationDate,
                        match.SubmissionDeadline, match.Link, 1 - match.Distance))
                    .ToList()))
            .SingleOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
    }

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
