using RagSample.Domain;

namespace RagSample.Tests.Domain;

public class SourceReferenceTests
{
    [Fact]
    public void From_MapsMetadataToSource()
    {
        var chunk = new VectorSearchResult
        {
            Id = "doc-1-chunk-1",
            Text = "some text",
            Metadata = new Dictionary<string, string>
            {
                ["fileName"] = "notes.txt",
                ["chunkIndex"] = "1",
            },
            Similarity = 0.85,
            Score = 0.03,
        };

        var source = SourceReference.From(chunk);

        Assert.Equal("notes.txt", source.DocumentName);
        Assert.Equal(1, source.ChunkIndex);
        Assert.Equal(0.85, source.Relevance);
    }

    [Fact]
    public void From_UnparseableChunkIndex_FallsBackToZero()
    {
        var chunk = new VectorSearchResult
        {
            Id = "chunk",
            Text = "some text",
            Metadata = new Dictionary<string, string> { ["chunkIndex"] = "not-a-number" },
            Similarity = 0.9,
            Score = 0.03,
        };

        Assert.Equal(0, SourceReference.From(chunk).ChunkIndex);
    }

    [Fact]
    public void From_MissingMetadata_FallsBackToEmptyNameAndZeroIndex()
    {
        var chunk = new VectorSearchResult
        {
            Id = "chunk",
            Text = "some text",
            Metadata = new Dictionary<string, string>(),
            Similarity = 0.9,
            Score = 0.03,
        };

        var source = SourceReference.From(chunk);

        Assert.Equal(string.Empty, source.DocumentName);
        Assert.Equal(0, source.ChunkIndex);
    }
}
