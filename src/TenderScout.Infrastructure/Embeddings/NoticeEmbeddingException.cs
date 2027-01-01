namespace TenderScout.Infrastructure.Embeddings;

/// <summary>A batch of notice titles could not be embedded. Batches saved earlier stay stored.</summary>
public sealed class NoticeEmbeddingException(string message, Exception? innerException = null)
    : Exception(message, innerException);
