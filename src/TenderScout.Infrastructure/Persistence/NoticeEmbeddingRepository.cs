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
        CancellationToken cancellationToken,
        bool withDescription = false) =>
        await dbContext.Notices
            .AsNoTracking()
            .Where(n => n.Id > afterNoticeId)
            .Where(n => !string.IsNullOrWhiteSpace(n.Title))
            .Where(n => withDescription
                ? n.ShortDescription != null && (n.DescriptionEmbedding == null || n.DescriptionEmbeddingModel != model)
                : n.Embedding == null || n.EmbeddingModel != model)
            .OrderBy(n => n.Id)
            .Take(limit)
            .Select(n => new NoticeToEmbed(n.Id, n.Title!, withDescription ? n.ShortDescription : null))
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
        CancellationToken cancellationToken = default,
        SimilarNoticeFilters? filters = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(publicationNumber);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, MaxSimilarResults);

        filters ??= new SimilarNoticeFilters();
        var notices = dbContext.Notices.AsNoTracking();
        var vectors = filters.WithDescription
            ? notices.Select(n => new { Notice = n, n.ProcedureId, Embedding = n.DescriptionEmbedding, Model = n.DescriptionEmbeddingModel })
            : notices.Select(n => new { Notice = n, n.ProcedureId, n.Embedding, Model = n.EmbeddingModel });
        var matchingNotices = FilterCandidates(notices, filters);
        var eligible = vectors.Where(n => matchingNotices.Any(match => match.Id == n.Notice.Id)
            && n.Embedding != null && n.Model == model);

        var source = vectors
            .Where(n => n.Notice.PublicationNumber == publicationNumber)
            .Select(n => new
            {
                n.Notice.Id,
                n.ProcedureId,
                n.Embedding,
                // A zero vector has undefined cosine distance, even when compared with itself.
                Ready = n.Embedding != null && n.Model == model && n.Embedding.CosineDistance(n.Embedding) <= 2,
            });

        return await source.Select(n => new SimilarNoticeSearchResult(
                n.Ready,
                eligible.Where(candidate => n.Ready && candidate.Notice.Id != n.Id
                        && (n.ProcedureId == null || candidate.ProcedureId != n.ProcedureId))
                    .Select(candidate => new
                    {
                        candidate.Notice.Id,
                        candidate.ProcedureId,
                        candidate.Notice.PublicationNumber,
                        candidate.Notice.Title,
                        candidate.Notice.BuyerName,
                        candidate.Notice.MainCpvCode,
                        candidate.Notice.PublicationDate,
                        candidate.Notice.SubmissionDeadline,
                        candidate.Notice.Link,
                        candidate.Notice.PerformanceRegions,
                        Distance = candidate.Embedding!.CosineDistance(n.Embedding!),
                    })
                    // A zero vector has undefined cosine distance; PostgreSQL orders its NaN above 2.
                    .Where(match => match.Distance <= 2)
                    // Keep the closest publication of a known procedure before applying the overall limit.
                    .Where(match => match.ProcedureId == null || !eligible
                        .Where(other => other.ProcedureId == match.ProcedureId && other.Notice.Id != match.Id)
                        .Select(other => new { other.Notice.Id, Distance = other.Embedding!.CosineDistance(n.Embedding!) })
                        .Any(other => other.Distance < match.Distance
                            || (other.Distance == match.Distance && other.Id < match.Id)))
                    .OrderBy(match => match.Distance)
                    .ThenBy(match => match.Id)
                    .Take(limit)
                    .Select(match => new SimilarNotice(
                        match.PublicationNumber, match.Title, match.BuyerName, match.MainCpvCode, match.PublicationDate,
                        match.SubmissionDeadline, match.Link, 1 - match.Distance, match.PerformanceRegions))
                    .ToList()))
            .SingleOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    private static IQueryable<NoticeEntity> FilterCandidates(IQueryable<NoticeEntity> notices, SimilarNoticeFilters filters)
    {
        if (filters.PublishedFrom is { } publishedFrom)
        {
            notices = notices.Where(n => n.PublicationDate >= publishedFrom);
        }

        if (filters.PublishedTo is { } publishedTo)
        {
            notices = notices.Where(n => n.PublicationDate <= publishedTo);
        }

        if (filters.DeadlineFrom is { } deadlineFrom)
        {
            notices = notices.Where(n => n.SubmissionDeadline >= deadlineFrom);
        }

        if (filters.DeadlineTo is { } deadlineTo)
        {
            notices = notices.Where(n => n.SubmissionDeadline <= deadlineTo);
        }

        if (filters.Regions is { Length: > 0 } regions)
        {
            notices = notices.Where(n => n.PerformanceRegions.Any(region => regions.Contains(region)));
        }

        return notices;
    }

    /// <summary>Saves a batch and returns the number of updated rows. Missing notices and changed titles are skipped.</summary>
    public Task<int> SaveAsync(
        string model,
        IReadOnlyList<NoticeEmbedding> embeddings,
        CancellationToken cancellationToken = default,
        bool withDescription = false)
    {
        ArgumentNullException.ThrowIfNull(embeddings);
        if (embeddings.Count == 0)
        {
            return Task.FromResult(0);
        }

        return dbContext.Database.CreateExecutionStrategy().ExecuteAsync(
            ct => SaveOnceAsync(model, embeddings, withDescription, ct),
            cancellationToken);
    }

    private async Task<int> SaveOnceAsync(
        string model,
        IReadOnlyList<NoticeEmbedding> embeddings,
        bool withDescription,
        CancellationToken cancellationToken)
    {
        var saved = 0;
        var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (transaction.ConfigureAwait(false))
        {
            foreach (var embedding in embeddings)
            {
                var vector = new Vector(embedding.Vector);

                var matching = dbContext.Notices.Where(n => n.Id == embedding.NoticeId && n.Title == embedding.SourceText);
                var update = withDescription
                    ? matching.Where(n => n.ShortDescription != null && n.ShortDescription == embedding.SourceDescription)
                        .ExecuteUpdateAsync(
                            setters => setters
                                .SetProperty(n => n.DescriptionEmbedding, vector)
                                .SetProperty(n => n.DescriptionEmbeddingModel, model),
                            cancellationToken)
                    : matching.ExecuteUpdateAsync(
                        setters => setters
                            .SetProperty(n => n.Embedding, vector)
                            .SetProperty(n => n.EmbeddingModel, model),
                        cancellationToken);
                saved += await update.ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return saved;
    }
}
