namespace RagSample.Tests.Core;

public class DocumentChunkerTests
{
    private readonly DocumentChunker _chunker = new(chunkSize: 10, chunkOverlap: 5);

    [Fact]
    public void ChunkText_MultipleSentences_SplitsWhenSizeExceeded()
    {
        var chunks = _chunker.ChunkText("aaaa. bbbb. cccc. dddd.", "src");

        Assert.Equal(3, chunks.Count);
        Assert.Equal(["aaaa bbbb", "bbbb cccc", "cccc dddd."], chunks.Select(c => c.Text));
    }

    [Fact]
    public void ChunkText_NextChunk_StartsWithOverlapFromPrevious()
    {
        var chunks = _chunker.ChunkText("aaaa. bbbb. cccc. dddd.", "src");

        // The overlap buffer keeps the last ~chunkOverlap characters, so each
        // chunk begins with the tail of the previous one.
        Assert.StartsWith("bbbb", chunks[1].Text);
        Assert.Contains("bbbb", chunks[0].Text);
        Assert.StartsWith("cccc", chunks[2].Text);
        Assert.Contains("cccc", chunks[1].Text);
    }

    [Fact]
    public void ChunkText_IdAndIndex_SequentialFromZero()
    {
        var chunks = _chunker.ChunkText("aaaa. bbbb. cccc. dddd.", "src");

        Assert.Equal(["src-chunk-0", "src-chunk-1", "src-chunk-2"], chunks.Select(c => c.Id));
        Assert.Equal([0, 1, 2], chunks.Select(c => c.ChunkIndex));
        Assert.All(chunks, c => Assert.Equal("src", c.DocId));
    }

    [Fact]
    public void ChunkText_SingleSentenceLongerThanChunkSize_OneOversizedChunk()
    {
        // Known behavior: a "sentence" without ". "/"\n\n" separators is never
        // split — it becomes a single chunk larger than the chunk size.
        var chunks = _chunker.ChunkText(new string('x', 50), "src");

        var chunk = Assert.Single(chunks);
        Assert.Equal(50, chunk.Text.Length);
        Assert.Equal(new string('x', 50), chunk.Text);
    }

    [Fact]
    public void ChunkText_EmptyContent_ReturnsEmptyList()
    {
        Assert.Empty(_chunker.ChunkText("", "src"));
    }

    [Fact]
    public void ChunkText_WhitespaceOnly_ReturnsEmptyList()
    {
        // A whitespace-only "sentence" trims to an empty string and is dropped:
        // IndexingEngine relies on zero chunks meaning "nothing to embed".
        Assert.Empty(_chunker.ChunkText("   ", "src"));
    }

    [Fact]
    public void ChunkText_Chunks_AreTrimmed()
    {
        var chunks = _chunker.ChunkText("aaaa. bbbb. cccc. dddd.", "src");

        Assert.All(chunks, c => Assert.Equal(c.Text.Trim(), c.Text));
    }

    [Fact]
    public void Constructor_NonPositiveChunkSize_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new DocumentChunker(chunkSize: 0));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(10)]
    [InlineData(11)]
    public void Constructor_OverlapOutsideRange_Throws(int chunkOverlap)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new DocumentChunker(chunkSize: 10, chunkOverlap: chunkOverlap)
        );
    }
}
