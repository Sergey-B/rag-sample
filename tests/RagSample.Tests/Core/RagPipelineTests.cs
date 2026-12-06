using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace RagSample.Tests.Core;

public class RagPipelineTests
{
    private static Document Doc => new("doc-1", "notes.txt", "Alpha one. Beta two. Gamma three.");

    private static RetrievalSettings Settings(double minSimilarity = 0.0) => new()
    {
        MinSimilarity = minSimilarity,
    };

    private static RagPipeline CreatePipeline(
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
            settings ?? Settings(), NullLogger<RetrievalEngine>.Instance
        );
        var answers = new AnswerComposer(chat.Client);

        return new RagPipeline(indexing, retrieval, answers);
    }

    [Fact]
    public async Task IndexDocumentAsync_StoresChunksUnderDocIdWithMetadata()
    {
        // Arrange
        var store = VectorStoreDouble.Create();
        var embedder = EmbeddingGeneratorDouble.Create();
        var pipeline = CreatePipeline(store, embedder, ChatClientDouble.Create());

        // Act
        await pipeline.IndexDocumentAsync(Doc, CancellationToken.None);

        // Assert
        Assert.Equal("doc-1", Assert.Single(store.UpsertedDocIds));
        var entries = Assert.Single(store.UpsertedEntries);
        Assert.NotEmpty(entries);
        Assert.All(entries, e => Assert.Equal("notes.txt", e.Metadata["fileName"]));
        // One batched embedding call: exactly one request per chunk.
        Assert.Equal(entries.Count, embedder.Requests.Count);
    }

    [Fact]
    public async Task IndexDocumentAsync_EmptyContent_ReplacesWithEmptyEntriesWithoutEmbedding()
    {
        // Arrange
        var store = VectorStoreDouble.Create();
        var embedder = EmbeddingGeneratorDouble.Create();
        var pipeline = CreatePipeline(store, embedder, ChatClientDouble.Create());
        var emptyDocument = new Document("doc-1", "notes.txt", "");

        // Act
        await pipeline.IndexDocumentAsync(emptyDocument, CancellationToken.None);

        // Assert: the old version is cleared and the embedding generator is
        // never called (the OpenAI SDK rejects empty input).
        Assert.Equal("doc-1", Assert.Single(store.UpsertedDocIds));
        Assert.Empty(Assert.Single(store.UpsertedEntries));
        Assert.Empty(embedder.Requests);
    }

    [Fact]
    public async Task IndexDocumentAsync_EmbeddingCountMismatch_ThrowsAndSkipsUpsert()
    {
        // The provider misbehaves and returns fewer vectors than chunks:
        // a silent Zip truncation would re-index the document incomplete.

        // Arrange: a document that produces two chunks (each sentence is at
        // the chunk-size limit), but the provider returns only one vector.
        var store = VectorStoreDouble.Create();
        var embedder = EmbeddingGeneratorDouble.Create(maxEmbeddings: 1);
        var pipeline = CreatePipeline(store, embedder, ChatClientDouble.Create());
        var longDocument = new Document(
            "doc-1", "notes.txt", new string('a', 2000) + ". " + new string('b', 2000) + "."
        );

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => pipeline.IndexDocumentAsync(longDocument, CancellationToken.None)
        );
        // No partial indexing: the store must not be touched at all.
        Assert.Empty(store.UpsertedDocIds);
    }

    [Fact]
    public async Task IndexDocumentAsync_NullDocument_ThrowsArgumentNullException()
    {
        // Arrange
        var pipeline = CreatePipeline(
            VectorStoreDouble.Create(), EmbeddingGeneratorDouble.Create(), ChatClientDouble.Create()
        );

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => pipeline.IndexDocumentAsync(null!, CancellationToken.None)
        );
    }

    [Fact]
    public async Task IndexDocumentAsync_BlankDocId_Throws()
    {
        // Arrange
        var pipeline = CreatePipeline(
            VectorStoreDouble.Create(), EmbeddingGeneratorDouble.Create(), ChatClientDouble.Create()
        );

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentException>(
            () => pipeline.IndexDocumentAsync(new Document("  ", "notes.txt", "some text"), CancellationToken.None)
        );
    }

    [Fact]
    public async Task QueryAsync_BlankQuestion_Throws()
    {
        // Arrange
        var pipeline = CreatePipeline(
            VectorStoreDouble.Create(), EmbeddingGeneratorDouble.Create(), ChatClientDouble.Create()
        );

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentException>(
            () => pipeline.QueryAsync("   ", CancellationToken.None)
        );
    }

    [Fact]
    public async Task QueryAsync_RerankerReceivesAllCandidates_BeforeThreshold()
    {
        // The re-ranker must see the full candidate pool: a strict minSimilarity
        // must not starve it. The threshold is applied after re-ranking.

        // Arrange
        var store = VectorStoreDouble.Create();
        store.ReturnFromHybridSearch(
            new VectorSearchResult
            {
                Id = "weak",
                Text = "weak text",
                Metadata = new Dictionary<string, string> { ["fileName"] = "weak.txt", ["chunkIndex"] = "0" },
                Similarity = 0.2,
                Score = 0.9,
            },
            new VectorSearchResult
            {
                Id = "strong",
                Text = "strong text",
                Metadata = new Dictionary<string, string> { ["fileName"] = "strong.txt", ["chunkIndex"] = "0" },
                Similarity = 0.9,
                Score = 0.9,
            }
        );
        var chat = ChatClientDouble.Create();
        var pipeline = CreatePipeline(store, EmbeddingGeneratorDouble.Create(), chat, Settings(minSimilarity: 0.5));

        // Act
        var response = await pipeline.QueryAsync("question", CancellationToken.None);

        // Assert: the re-ranker prompt (first chat request) contains BOTH texts.
        var rerankerPrompt = Assert.Single(chat.Requests[0], m => m.Role == ChatRole.User);
        Assert.Contains("weak text", rerankerPrompt.Text);
        Assert.Contains("strong text", rerankerPrompt.Text);
        // The threshold still filters the final sources by similarity.
        var source = Assert.Single(response.Sources);
        Assert.Equal("strong.txt", source.DocumentName);
    }

    [Fact]
    public async Task QueryAsync_RetrievesExtendedCandidatePool()
    {
        // Arrange
        var store = VectorStoreDouble.Create();
        store.ReturnFromHybridSearch();
        var pipeline = CreatePipeline(
            store, EmbeddingGeneratorDouble.Create(), ChatClientDouble.Create()
        );

        // Act
        await pipeline.QueryAsync("question", CancellationToken.None);

        // Assert: the pool is wide enough for the re-ranker to work with.
        Assert.Equal(20, Assert.Single(store.HybridTopKs));
    }

    [Fact]
    public async Task QueryAsync_NoRetrievedChunks_SkipsTheLlm()
    {
        // Nothing retrieved: no LLM round-trip — the grounded prompt would only
        // make the model echo its "no information" fallback.

        // Arrange
        var store = VectorStoreDouble.Create();
        store.ReturnFromHybridSearch();
        var chat = ChatClientDouble.Create();
        var pipeline = CreatePipeline(store, EmbeddingGeneratorDouble.Create(), chat);

        // Act
        var response = await pipeline.QueryAsync("question", CancellationToken.None);

        // Assert
        Assert.Empty(chat.Requests);
        Assert.Equal(AnswerComposer.NoContextAnswer, response.Answer);
        Assert.Empty(response.Sources);
    }

    [Fact]
    public async Task QueryAsync_MinSimilarity_FiltersOnSimilarityNotRankingScore()
    {
        // minSimilarity speaks in cosine-similarity terms: a candidate with a high
        // ranking score but low semantic similarity must be dropped.

        // Arrange
        var store = VectorStoreDouble.Create();
        store.ReturnFromHybridSearch(
            new VectorSearchResult
            {
                Id = "weak",
                Text = "weak text",
                Metadata = new Dictionary<string, string> { ["fileName"] = "weak.txt", ["chunkIndex"] = "0" },
                Similarity = 0.2,
                Score = 0.9,
            },
            new VectorSearchResult
            {
                Id = "strong",
                Text = "strong text",
                Metadata = new Dictionary<string, string> { ["fileName"] = "strong.txt", ["chunkIndex"] = "0" },
                Similarity = 0.9,
                Score = 0.9,
            }
        );
        var pipeline = CreatePipeline(
            store, EmbeddingGeneratorDouble.Create(), ChatClientDouble.Create(), Settings(minSimilarity: 0.5)
        );

        // Act
        var response = await pipeline.QueryAsync("question", CancellationToken.None);

        // Assert
        var source = Assert.Single(response.Sources);
        Assert.Equal("strong.txt", source.DocumentName);
    }

    [Fact]
    public async Task QueryAsync_BuildsContextFromHybridResultsAndReturnsSources()
    {
        // Arrange
        var store = VectorStoreDouble.Create();
        store.ReturnFromHybridSearch(
            new VectorSearchResult
            {
                Id = "doc-1-chunk-0",
                Text = "alpha text",
                Metadata = new Dictionary<string, string>
                {
                    ["fileName"] = "notes.txt",
                    ["chunkIndex"] = "0",
                },
                Similarity = 0.9,
                Score = 0.9,
            }
        );
        var chat = ChatClientDouble.Create();
        chat.ResponseText = "the answer";
        var pipeline = CreatePipeline(store, EmbeddingGeneratorDouble.Create(), chat);

        // Act
        var response = await pipeline.QueryAsync("what about alpha?", CancellationToken.None);

        // Assert
        Assert.Equal("the answer", response.Answer);
        var source = Assert.Single(response.Sources);
        Assert.Equal("notes.txt", source.DocumentName);
        Assert.Equal(0, source.ChunkIndex);
        Assert.Equal(0.9, source.Relevance);

        // The context prompt contains the retrieved text. Two chat requests happen:
        // one from the re-ranker and one for the final answer.
        var system = chat.Requests.SelectMany(r => r).Single(m => m.Role == ChatRole.System);
        Assert.Contains("alpha text", system.Text);
    }
}
