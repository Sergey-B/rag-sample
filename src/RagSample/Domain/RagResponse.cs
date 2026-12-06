namespace RagSample.Domain;

public record RagResponse(string Answer, IReadOnlyList<SourceReference> Sources);

public record SourceReference(
    /// <summary>File name the chunk came from (metadata["fileName"]).</summary>
    string DocumentName,
    /// <summary>Zero-based position of the chunk inside its document.</summary>
    int ChunkIndex,
    /// <summary>
    /// Pure cosine similarity at retrieval time. The final ordering of sources
    /// is decided by the re-ranker, so Relevance is not the ranking criterion.
    /// </summary>
    double Relevance
)
{
    /// <summary>
    /// Single owner of the source-mapping rules: a missing or unparseable
    /// chunkIndex degrades to 0, a missing fileName to an empty string.
    /// </summary>
    public static SourceReference From(VectorSearchResult chunk) => new(
        DocumentName: chunk.Metadata.GetValueOrDefault("fileName", string.Empty),
        ChunkIndex: int.TryParse(chunk.Metadata.GetValueOrDefault("chunkIndex"), out var index) ? index : 0,
        Relevance: chunk.Similarity
    );
}
