using RagSample.Domain;

namespace RagSample.Tests.Domain;

public class VectorEntryTests
{
    [Fact]
    public void FromChunk_CarriesChunkTextAndId()
    {
        var document = new Document("doc-1", "notes.txt", "content");
        var chunk = DocumentChunk.Create("doc-1", chunkIndex: 2, text: "chunk text");
        var embedding = new float[] { 0.1f, 0.2f };

        var entry = VectorEntry.FromChunk(document, chunk, embedding);

        Assert.Equal("doc-1-chunk-2", entry.Id);
        Assert.Equal("chunk text", entry.Text);
        Assert.Equal(embedding, entry.Embedding);
    }

    [Fact]
    public void FromChunk_MetadataContract_FileNameAndChunkIndex()
    {
        var document = new Document("doc-1", "notes.txt", "content");
        var chunk = DocumentChunk.Create("doc-1", chunkIndex: 2, text: "chunk text");

        var metadata = VectorEntry.FromChunk(document, chunk, []).Metadata;

        Assert.Equal("notes.txt", metadata["fileName"]);
        Assert.Equal("2", metadata["chunkIndex"]);
        // The document id lives in the doc_id column, not in metadata.
        Assert.Equal(2, metadata.Count);
    }
}
