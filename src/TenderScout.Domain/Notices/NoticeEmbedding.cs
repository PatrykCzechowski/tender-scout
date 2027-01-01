namespace TenderScout.Domain.Notices;

/// <summary>A notice title waiting for an embedding.</summary>
public sealed record NoticeToEmbed(long NoticeId, string Text, string? Description = null)
{
    public string Input => Description is null ? Text : Text + "\n" + Description;
}

/// <summary>The vector generated for a notice and the original title used to generate it.</summary>
public sealed record NoticeEmbedding(long NoticeId, string SourceText, ReadOnlyMemory<float> Vector, string? SourceDescription = null)
{
    public const int Dimensions = 1024;
}
