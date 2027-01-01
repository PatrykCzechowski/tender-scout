namespace TenderScout.Infrastructure.Embeddings;

/// <summary>
/// Settings for generating embeddings, bound from the <c>Embedding</c> section.
/// </summary>
public sealed class EmbeddingOptions
{
    public const string SectionName = "Embedding";

    /// <summary>Base address of the Ollama server. Set it in user secrets or the environment, never in the repository.</summary>
    public string Endpoint { get; set; } = string.Empty;

    /// <summary>Model name, compared exactly with the stored model name.</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>Maximum texts per request. Each batch is saved separately.</summary>
    public int BatchSize { get; set; } = 32;

    /// <summary>Time limit of one attempt at a batch. Generous, because the first request after a pause loads the model.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromMinutes(2);
}
