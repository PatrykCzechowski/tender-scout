using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TenderScout.Domain.Notices;
using TenderScout.Infrastructure.Persistence;

namespace TenderScout.Infrastructure.Embeddings;

public sealed record NoticeEmbeddingReport(int Embedded, int Skipped, int Batches);

/// <summary>Generates embeddings for pending notice titles using the configured model.</summary>
public sealed partial class NoticeEmbedder(
    IEmbeddingGenerator<string, Embedding<float>> generator,
    NoticeEmbeddingRepository repository,
    IOptions<EmbeddingOptions> options,
    ILogger<NoticeEmbedder> logger)
{
    /// <summary>Processes notices in ID order. Titles changed during generation are available on a later run.</summary>
    public async Task<NoticeEmbeddingReport> RunAsync(CancellationToken cancellationToken = default, bool withDescription = false)
    {
        var settings = options.Value;
        var embedded = 0;
        var skipped = 0;
        var batches = 0;
        long afterNoticeId = 0;

        while (true)
        {
            var batch = await repository
                .GetPendingAfterAsync(settings.Model, settings.BatchSize, afterNoticeId, cancellationToken, withDescription)
                .ConfigureAwait(false);
            if (batch.Count == 0)
            {
                break;
            }

            var vectors = await GenerateAsync(batch, batches + 1, cancellationToken).ConfigureAwait(false);
            var saved = await repository.SaveAsync(settings.Model, vectors, cancellationToken, withDescription).ConfigureAwait(false);
            embedded += saved;
            skipped += batch.Count - saved;
            batches++;
            afterNoticeId = batch[^1].NoticeId;
        }

        LogFinished(logger, embedded, skipped, batches, settings.Model, withDescription);
        return new NoticeEmbeddingReport(embedded, skipped, batches);
    }

    private async Task<List<NoticeEmbedding>> GenerateAsync(
        IReadOnlyList<NoticeToEmbed> batch,
        int batchNumber,
        CancellationToken cancellationToken)
    {
        var batchDescription = $"Notice embedding batch {batchNumber} (notices {batch[0].NoticeId}..{batch[^1].NoticeId})";
        GeneratedEmbeddings<Embedding<float>> generated;
        try
        {
            generated = await generator
                .GenerateAsync(batch.Select(notice => notice.Input), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new NoticeEmbeddingException($"{batchDescription}: the embedding generator failed: {ex.Message}", ex);
        }

        if (generated.Count != batch.Count)
        {
            throw new NoticeEmbeddingException($"{batchDescription}: expected {batch.Count} vectors, got {generated.Count}.");
        }

        var vectors = new List<NoticeEmbedding>(batch.Count);
        for (var i = 0; i < batch.Count; i++)
        {
            var notice = batch[i];
            var vector = generated[i].Vector;
            if (vector.Length != NoticeEmbedding.Dimensions)
            {
                throw new NoticeEmbeddingException(
                    $"{batchDescription}: expected {NoticeEmbedding.Dimensions} dimensions, got {vector.Length} for notice {notice.NoticeId}.");
            }

            vectors.Add(new NoticeEmbedding(notice.NoticeId, notice.Text, vector, notice.Description));
        }

        return vectors;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Notice embedding finished: {Embedded} stored, {Skipped} skipped in {Batches} batches with model {Model}, including description: {WithDescription}")]
    private static partial void LogFinished(ILogger logger, int embedded, int skipped, int batches, string model, bool withDescription);
}
