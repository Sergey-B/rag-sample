using RagSample.Domain;

namespace RagSample.Tests.Domain;

public class DocumentChunkTests
{
    [Fact]
    public void Create_ComposesIdByConvention()
    {
        var chunk = DocumentChunk.Create("doc-1", chunkIndex: 3, text: "some text");

        Assert.Equal("doc-1-chunk-3", chunk.Id);
        Assert.Equal("doc-1", chunk.DocId);
        Assert.Equal(3, chunk.ChunkIndex);
        Assert.Equal("some text", chunk.Text);
    }

    [Fact]
    public void Create_IdFormat_IsParseableByTheSchemaMigration()
    {
        // The migration in DocumentEmbeddingsSchema backfills doc_id via the
        // regexp '-chunk-\d+$' — the convention must stay compatible.
        var chunk = DocumentChunk.Create("doc-1", chunkIndex: 0, text: "some text");

        Assert.Matches(@"^.+-chunk-\d+$", chunk.Id);
    }
}
