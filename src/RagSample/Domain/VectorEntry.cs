namespace RagSample.Domain;

public class VectorEntry
{
    public required string Id { get; init; }
    public required string Text { get; init; }
    public required float[] Embedding { get; init; }
    public required Dictionary<string, string> Metadata { get; init; }

    /// <summary>
    /// Single owner of the metadata contract: "fileName" is the display name,
    /// "chunkIndex" the position inside the document. The document id itself
    /// lives in the doc_id column, not in metadata.
    /// </summary>
    public static VectorEntry FromChunk(
        Document document, DocumentChunk chunk, float[] embedding
    ) => new()
    {
        Id = chunk.Id,
        Text = chunk.Text,
        Embedding = embedding,
        Metadata = new Dictionary<string, string>
        {
            ["fileName"] = document.FileName,
            ["chunkIndex"] = chunk.ChunkIndex.ToString(),
        },
    };
}
