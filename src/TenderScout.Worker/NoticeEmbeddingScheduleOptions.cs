namespace TenderScout.Worker;

public sealed class NoticeEmbeddingScheduleOptions
{
    public const string SectionName = "NoticeEmbedding";

    public bool Enabled { get; set; } = true;

    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(5);

    internal bool IsValid() =>
        Interval >= TimeSpan.FromSeconds(1)
        && Interval <= TimeSpan.FromMilliseconds(uint.MaxValue - 1);
}
