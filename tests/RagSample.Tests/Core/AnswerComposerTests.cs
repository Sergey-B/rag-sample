using Microsoft.Extensions.AI;

namespace RagSample.Tests.Core;

public class AnswerComposerTests
{
    private static VectorSearchResult Chunk(string text, string fileName, string chunkIndex, double similarity) => new()
    {
        Id = "chunk",
        Text = text,
        Metadata = new Dictionary<string, string> { ["fileName"] = fileName, ["chunkIndex"] = chunkIndex },
        Similarity = similarity,
        Score = similarity,
    };

    private static AnswerComposer Create(ChatClientDouble chat) => new(chat.Client);

    [Fact]
    public async Task ComposeAsync_BuildsGroundedPromptWithContext()
    {
        // Arrange
        var chat = ChatClientDouble.Create();
        chat.ResponseText = "the answer";
        var composer = Create(chat);
        var top = new List<VectorSearchResult>
        {
            Chunk("alpha text", "notes.txt", "0", 0.9),
            Chunk("beta text", "notes.txt", "1", 0.8),
        };

        // Act
        var response = await composer.ComposeAsync("what about alpha?", top, CancellationToken.None);

        // Assert
        Assert.Equal("the answer", response.Answer);
        var system = Assert.Single(chat.Requests.Single(), m => m.Role == ChatRole.System);
        Assert.Contains("based ONLY on the following context", system.Text);
        Assert.Contains("alpha text", system.Text);
        Assert.Contains("beta text", system.Text);
    }

    [Fact]
    public async Task ComposeAsync_MapsSourcesFromMetadata()
    {
        // Arrange
        var composer = Create(ChatClientDouble.Create());
        var top = new List<VectorSearchResult>
        {
            Chunk("alpha text", "notes.txt", "1", 0.85),
        };

        // Act
        var response = await composer.ComposeAsync("question", top, CancellationToken.None);

        // Assert
        var source = Assert.Single(response.Sources);
        Assert.Equal("notes.txt", source.DocumentName);
        Assert.Equal(1, source.ChunkIndex);
        Assert.Equal(0.85, source.Relevance);
    }

    [Fact]
    public async Task ComposeAsync_UnparseableChunkIndex_FallsBackToZero()
    {
        // Arrange
        var composer = Create(ChatClientDouble.Create());
        var top = new List<VectorSearchResult>
        {
            Chunk("alpha text", "notes.txt", "not-a-number", 0.9),
        };

        // Act
        var response = await composer.ComposeAsync("question", top, CancellationToken.None);

        // Assert
        Assert.Equal(0, Assert.Single(response.Sources).ChunkIndex);
    }

    [Fact]
    public async Task ComposeAsync_MissingMetadata_FallsBackToEmptyName()
    {
        // Arrange
        var composer = Create(ChatClientDouble.Create());
        var top = new List<VectorSearchResult>
        {
            new()
            {
                Id = "chunk",
                Text = "alpha text",
                Metadata = new Dictionary<string, string>(),
                Similarity = 0.9,
                Score = 0.9,
            },
        };

        // Act
        var response = await composer.ComposeAsync("question", top, CancellationToken.None);

        // Assert
        var source = Assert.Single(response.Sources);
        Assert.Equal(string.Empty, source.DocumentName);
        Assert.Equal(0, source.ChunkIndex);
    }

    [Fact]
    public async Task ComposeAsync_NoChunks_EmptyContextAndSources()
    {
        // Arrange
        var chat = ChatClientDouble.Create();
        var composer = Create(chat);

        // Act
        var response = await composer.ComposeAsync("question", [], CancellationToken.None);

        // Assert: the grounded prompt still goes out with an empty context,
        // the system instruction makes the model answer "no information".
        var system = Assert.Single(chat.Requests.Single(), m => m.Role == ChatRole.System);
        Assert.Contains("Context:", system.Text);
        Assert.Empty(response.Sources);
    }
}
