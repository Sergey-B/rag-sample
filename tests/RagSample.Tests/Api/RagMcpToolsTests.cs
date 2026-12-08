using Microsoft.Extensions.Logging.Abstractions;
using RagSample.Core;
using RagSample.Domain;

namespace RagSample.Tests.Api;

public class RagMcpToolsTests
{
    private static RetrievalSettings Settings(double minSimilarity = 0.0) => new()
    {
        MinSimilarity = minSimilarity,
    };

    private static (
        RagMcpTools Tools,
        VectorStoreDouble Store,
        EmbeddingGeneratorDouble Embedder,
        ChatClientDouble Chat
    ) Create(RetrievalSettings? settings = null)
    {
        var store = VectorStoreDouble.Create();
        var embedder = EmbeddingGeneratorDouble.Create();
        var chat = ChatClientDouble.Create();
        var pipeline = RagPipelineTestsHelper.CreatePipeline(store, embedder, chat, settings);
        return (new RagMcpTools(pipeline), store, embedder, chat);
    }

    [Fact]
    public async Task QueryAsync_ReturnsPipelineResultVerbatim()
    {
        // Arrange
        var chat = ChatClientDouble.Create();
        chat.ResponseText = "the answer";
        var store = VectorStoreDouble.Create();
        store.ReturnFromHybridSearch(
            new VectorSearchResult
            {
                Id = "doc-chunk-1",
                Text = "alpha text",
                Metadata = new Dictionary<string, string> { ["fileName"] = "notes.txt", ["chunkIndex"] = "1" },
                Similarity = 0.9,
                Score = 0.9,
            }
        );
        var embedder = EmbeddingGeneratorDouble.Create();
        var tools = new RagMcpTools(RagPipelineTestsHelper.CreatePipeline(store, embedder, chat));

        // Act
        var response = await tools.QueryAsync("question", CancellationToken.None);

        // Assert: the tool mirrors the HTTP use-case shape (answer + sources).
        Assert.Equal("the answer", response.Answer);
        var source = Assert.Single(response.Sources);
        Assert.Equal("notes.txt", source.DocumentName);
        Assert.Equal(1, source.ChunkIndex);
        Assert.Equal(0.9, source.Relevance);
    }

    [Fact]
    public async Task QueryAsync_EmptyKnowledgeBase_ShortCircuitsWithoutChat()
    {
        // Arrange: nothing retrieved — the pipeline must skip the LLM round-trip
        // and return the shared no-context answer with no sources.
        var store = VectorStoreDouble.Create();
        store.ReturnFromHybridSearch();
        var chat = ChatClientDouble.Create();
        var embedder = EmbeddingGeneratorDouble.Create();
        var tools = new RagMcpTools(RagPipelineTestsHelper.CreatePipeline(store, embedder, chat));

        // Act
        var response = await tools.QueryAsync("question", CancellationToken.None);

        // Assert
        Assert.Equal(AnswerComposer.NoContextAnswer, response.Answer);
        Assert.Empty(response.Sources);
        Assert.Empty(chat.Requests);
    }

    [Fact]
    public async Task QueryAsync_BlankQuestion_Throws()
    {
        // Arrange: same ArgumentException guard as the HTTP path; the MCP SDK
        // converts it into a tool-level error result.
        var (tools, _, _, _) = Create();

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentException>(
            () => tools.QueryAsync("   ", CancellationToken.None)
        );
    }

    [Fact]
    public async Task IndexAsync_MissingDocId_FallsBackToFileName()
    {
        // Arrange
        var (tools, store, embedder, chat) = Create();

        // Act
        var confirmation = await tools.IndexAsync(
            "notes.txt", "Alpha one. Beta two.", docId: null, CancellationToken.None
        );

        // Assert
        Assert.Equal("Document indexed successfully", confirmation);
        Assert.Equal(["notes.txt"], store.UpsertedDocIds);
        var entries = Assert.Single(store.UpsertedEntries);
        Assert.NotEmpty(entries);
        // The content was chunked and embedded (same use-case as HTTP indexing).
        Assert.NotEmpty(embedder.Requests);
    }

    [Fact]
    public async Task IndexAsync_ExplicitDocId_ReplacesPreviousVersion()
    {
        // Arrange
        var (tools, store, embedder, chat) = Create();
        await tools.IndexAsync("notes.txt", "Alpha one.", "doc-1", CancellationToken.None);

        // Act
        await tools.IndexAsync("notes.txt", "Alpha one. Beta two.", "doc-1", CancellationToken.None);

        // Assert: atomic replace — two upsert calls, latest wins for the doc id.
        Assert.Equal(["doc-1", "doc-1"], store.UpsertedDocIds);
    }
}

/// <summary>
/// Shared pipeline factory for tool-level tests; mirrors the wiring used by
/// RagPipelineTests so the doubles drive the same path.
/// </summary>
internal static class RagPipelineTestsHelper
{
    public static RagPipeline CreatePipeline(
        VectorStoreDouble store,
        EmbeddingGeneratorDouble embedder,
        ChatClientDouble chat,
        RetrievalSettings? settings = null
    )
    {
        var indexing = new IndexingEngine(
            new DocumentChunker(), embedder.Generator, store.Store, NullLogger<IndexingEngine>.Instance
        );
        var retrieval = new RetrievalEngine(
            embedder.Generator, store.Store,
            new ReRanker(chat.Client, NullLogger<ReRanker>.Instance),
            settings ?? new RetrievalSettings(), NullLogger<RetrievalEngine>.Instance
        );
        return new RagPipeline(indexing, retrieval, new AnswerComposer(chat.Client));
    }
}
