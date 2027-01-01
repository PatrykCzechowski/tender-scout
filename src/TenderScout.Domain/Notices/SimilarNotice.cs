namespace TenderScout.Domain.Notices;

/// <summary>A notice ranked by cosine similarity to the source notice.</summary>
public sealed record SimilarNotice(
    string PublicationNumber,
    string? Title,
    string? BuyerName,
    string? MainCpvCode,
    DateOnly PublicationDate,
    DateOnly? SubmissionDeadline,
    string? Link,
    double Similarity,
    IReadOnlyList<string>? PerformanceRegions = null);

public sealed record SimilarNoticeFilters(
    bool WithDescription = false,
    DateOnly? PublishedFrom = null,
    DateOnly? PublishedTo = null,
    DateOnly? DeadlineFrom = null,
    DateOnly? DeadlineTo = null,
    string[]? Regions = null);

/// <summary>The source's readiness for the selected model and the matches found.</summary>
public sealed record SimilarNoticeSearchResult(bool Ready, IReadOnlyList<SimilarNotice> Notices);
