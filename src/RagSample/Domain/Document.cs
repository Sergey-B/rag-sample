namespace RagSample.Domain;

public record Document(string DocId, string FileName, string Content);

public class DocumentChunk
{
    public required string Id { get; init; }
    public required string Text { get; init; }
    public required string DocId { get; init; }
    public required int ChunkIndex { get; init; }

    /// <summary>
    /// Single owner of the "{docId}-chunk-{index}" id convention. The schema
    /// migration (DocumentEmbeddingsSchema) parses this format to backfill
    /// doc_id — changing the format here must go together with it.
    /// </summary>
    public static DocumentChunk Create(string docId, int chunkIndex, string text) => new()
    {
        Id = $"{docId}-chunk-{chunkIndex}",
        DocId = docId,
        Text = text,
        ChunkIndex = chunkIndex,
    };
}
