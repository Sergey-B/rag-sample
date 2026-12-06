public record Document(string DocId, string FileName, string Content);

public class DocumentChunk
{
    public required string Id { get; init; }
    public required string Text { get; init; }
    public required string SourceId { get; init; }
    public required int ChunkIndex { get; init; }
}
