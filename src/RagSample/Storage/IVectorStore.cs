using RagSample.Domain;

namespace RagSample.Storage;

public interface IVectorStore
{
    /// <summary>
    /// Atomically replaces all chunks of the given document: removes stale
    /// chunks from previous versions and upserts the new ones.
    /// </summary>
    Task UpsertDocumentAsync(
        string docId,
        IReadOnlyList<VectorEntry> entries,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Semantic (vector) + keyword (full-text) retrieval fused with Reciprocal
    /// Rank Fusion into one ranked list.
    /// </summary>
    Task<List<VectorSearchResult>> HybridSearchAsync(
        float[] queryEmbedding,
        string queryText,
        int topK,
        CancellationToken cancellationToken = default
    );
}
