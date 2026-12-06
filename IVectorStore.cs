public interface IVectorStore
{
    /// <summary>
    /// Atomically replaces all chunks of the given source: removes stale
    /// chunks from previous versions and upserts the new ones.
    /// </summary>
    Task UpsertDocumentAsync(
        string sourceId,
        IReadOnlyList<VectorEntry> entries,
        CancellationToken cancellationToken = default
    );

    Task<List<VectorSearchResult>> SearchAsync(
        float[] queryEmbedding, int topK = 5, CancellationToken cancellationToken = default
    );
}
