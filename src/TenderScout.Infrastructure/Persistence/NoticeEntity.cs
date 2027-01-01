using Pgvector;
using TenderScout.Domain.Notices;

namespace TenderScout.Infrastructure.Persistence;

/// <summary>
/// Row of the <c>notices</c> table: a <see cref="Notice"/> plus bookkeeping columns.
/// </summary>
public sealed class NoticeEntity
{
    public long Id { get; private set; }

    public required string PublicationNumber { get; init; }

    public Guid? ProcedureId { get; set; }

    public string? Title { get; set; }

    public string? ShortDescription { get; set; }

    public List<string> PerformanceRegions { get; set; } = [];

    public string? BuyerName { get; set; }

    public string? MainCpvCode { get; set; }

    public List<string> CpvCodes { get; set; } = [];

    public DateOnly PublicationDate { get; set; }

    public DateOnly? SubmissionDeadline { get; set; }

    public string? Link { get; set; }

    public Vector? Embedding { get; set; }

    public string? EmbeddingModel { get; set; }

    public Vector? DescriptionEmbedding { get; set; }

    public string? DescriptionEmbeddingModel { get; set; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset UpdatedAt { get; set; }

    internal static NoticeEntity Create(Notice notice, DateTimeOffset now)
    {
        var entity = new NoticeEntity
        {
            PublicationNumber = notice.PublicationNumber,
            CreatedAt = now,
            UpdatedAt = now,
        };
        entity.Apply(notice);
        return entity;
    }

    /// <summary>Copies the notice's fields; EF change tracking then tells whether anything actually changed.</summary>
    internal void Apply(Notice notice)
    {
        // Older queue messages and incomplete refreshes can omit the identifier.
        if (notice.ProcedureId is { } procedureId && procedureId != Guid.Empty)
        {
            ProcedureId = procedureId;
        }

        Title = notice.Title;
        if (notice.SearchMetadata is { } metadata)
        {
            ShortDescription = metadata.ShortDescription;
            PerformanceRegions = [.. metadata.PerformanceRegions];
        }

        BuyerName = notice.BuyerName;
        MainCpvCode = notice.MainCpvCode;
        CpvCodes = [.. notice.CpvCodes];
        PublicationDate = notice.PublicationDate;
        SubmissionDeadline = notice.SubmissionDeadline;
        Link = notice.Link?.AbsoluteUri;
    }

    internal Notice ToNotice() =>
        new(
            PublicationNumber,
            Title,
            BuyerName,
            MainCpvCode,
            CpvCodes,
            PublicationDate,
            SubmissionDeadline,
            Link is null ? null : new Uri(Link))
        {
            ProcedureId = ProcedureId,
            SearchMetadata = ShortDescription is null && PerformanceRegions.Count == 0
                ? null
                : new NoticeSearchMetadata(ShortDescription, PerformanceRegions),
        };
}
