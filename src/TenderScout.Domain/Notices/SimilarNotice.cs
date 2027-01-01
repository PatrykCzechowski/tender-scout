namespace TenderScout.Domain.Notices;

/// <summary>A notice ranked by the cosine similarity of its title to the source title.</summary>
public sealed record SimilarNotice(
    string PublicationNumber,
    string? Title,
    string? BuyerName,
    string? MainCpvCode,
    DateOnly PublicationDate,
    DateOnly? SubmissionDeadline,
    string? Link,
    double Similarity);

/// <summary>The source's readiness for the selected model and the matches found.</summary>
public sealed record SimilarNoticeSearchResult(bool Ready, IReadOnlyList<SimilarNotice> Notices);
