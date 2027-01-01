namespace TenderScout.Domain.Notices;

/// <summary>A notice title waiting for an embedding.</summary>
public sealed record NoticeToEmbed(long NoticeId, string Text);

/// <summary>The vector generated for a notice and the original title used to generate it.</summary>
public sealed record NoticeEmbedding(long NoticeId, string SourceText, ReadOnlyMemory<float> Vector)
{
    public const int Dimensions = 1024;
}
