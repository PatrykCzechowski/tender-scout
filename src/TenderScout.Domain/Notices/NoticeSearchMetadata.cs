namespace TenderScout.Domain.Notices;

public sealed record NoticeSearchMetadata(string? ShortDescription, IReadOnlyList<string> PerformanceRegions);
