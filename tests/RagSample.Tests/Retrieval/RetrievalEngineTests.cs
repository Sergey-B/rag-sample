using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace RagSample.Tests.Retrieval;

public class RetrievalEngineTests
{
    private static VectorSearchResult Result(
        string id, string text, double similarity, double score, bool matchedByVector = true
    ) => new()
    {
        Id = id,
        Text = text,
        Metadata = new Dictionary<string, string>(),
        Similarity = similarity,
        Score = score,
        MatchedByVector = matchedByVector,
    };

    private static (RetrievalEngine Engine, VectorStoreDouble Store, EmbeddingGeneratorDouble Embedder) Create(
        RetrievalSettings? settings = null
    )
    {
        var store = VectorStoreDouble.Create();
        var embedder = EmbeddingGeneratorDouble.Create();
        var engine = new RetrievalEngine(
            embedder.Generator, store.Store,
            new ReRanker(ChatClientDouble.Create().Client, NullLogger<ReRanker>.Instance),
            settings ?? new RetrievalSettings(), NullLogger<RetrievalEngine>.Instance
        );
        return (engine, store, embedder);
    }

    [Fact]
    public async Task RetrieveAsync_EmbedsQuestionAndUsesConfiguredPoolSize()
    {
        // Arrange
        var (engine, store, embedder) = Create(new RetrievalSettings { CandidatePoolSize = 33 });
        store.ReturnFromHybridSearch();

        // Act
        await engine.RetrieveAsync("what about alpha?", CancellationToken.None);

        // Assert: the question goes to the embedding generator, the pool size — to the store.
        Assert.Equal(["what about alpha?"], embedder.Requests);
        Assert.Equal(33, Assert.Single(store.HybridTopKs));
    }

    [Fact]
    public async Task RetrieveAsync_RerankerFallback_ReturnsStoreOrdering()
    {
        // Arrange: the re-ranker falls back (unparseable reply), so the hybrid
        // (RRF) ordering from the store must pass through.
        var (engine, store, _) = Create();
        store.ReturnFromHybridSearch(
            Result("first", "first text", 0.9, 0.032),
            Result("second", "second text", 0.2, 0.016)
        );

        var top = await engine.RetrieveAsync("question", CancellationToken.None);

        Assert.Equal(["first", "second"], top.Select(r => r.Id));
    }

    [Fact]
    public async Task RetrieveAsync_MinSimilarity_FiltersOnSimilarityNotRankingScore()
    {
        // minSimilarity speaks in cosine-similarity terms: a candidate with a
        // high ranking score but low semantic similarity must be dropped.

        // Arrange
        var (engine, store, _) = Create(new RetrievalSettings { MinSimilarity = 0.5 });
        store.ReturnFromHybridSearch(
            Result("weak", "weak text", 0.2, 0.9),
            Result("strong", "strong text", 0.9, 0.9)
        );

        // Act
        var top = await engine.RetrieveAsync("question", CancellationToken.None);

        // Assert
        Assert.Equal(["strong"], top.Select(r => r.Id));
    }

    [Fact]
    public async Task RetrieveAsync_KeywordOnlyMatch_SurvivesSimilarityThreshold()
    {
        // A keyword-only hit has no cosine (Similarity = 0): the threshold must
        // not discard it, or hybrid search silently collapses to its vector branch.

        // Arrange
        var (engine, store, _) = Create(new RetrievalSettings { MinSimilarity = 0.5 });
        store.ReturnFromHybridSearch(
            Result("vector", "vector text", 0.9, 0.9),
            Result("keyword", "keyword text", 0.0, 0.8, matchedByVector: false)
        );

        // Act
        var top = await engine.RetrieveAsync("question", CancellationToken.None);

        // Assert
        Assert.Equal(["vector", "keyword"], top.Select(r => r.Id));
    }

    [Fact]
    public async Task RetrieveAsync_StrictThreshold_LogsKeywordOnlyBypass()
    {
        // Keyword-only matches bypass a strict threshold by design; the bypass
        // must be visible in logs so the weakened safety net is not silent.

        // Arrange
        var store = VectorStoreDouble.Create();
        store.ReturnFromHybridSearch(
            Result("keyword", "keyword text", 0.0, 0.8, matchedByVector: false)
        );
        var logger = new LoggerSpy<RetrievalEngine>();
        var engine = new RetrievalEngine(
            EmbeddingGeneratorDouble.Create().Generator, store.Store,
            new ReRanker(ChatClientDouble.Create().Client, NullLogger<ReRanker>.Instance),
            new RetrievalSettings { MinSimilarity = 0.5 }, logger
        );

        // Act
        await engine.RetrieveAsync("question", CancellationToken.None);

        // Assert
        Assert.Contains(
            logger.Entries,
            e => e.Level == LogLevel.Information && e.Message.Contains("bypassed")
        );
    }

    [Fact]
    public async Task RetrieveAsync_ZeroThreshold_NoBypassLog()
    {
        // With the default (non-strict) threshold nothing bypasses anything:
        // no bypass log entry is expected.

        // Arrange
        var store = VectorStoreDouble.Create();
        store.ReturnFromHybridSearch(
            Result("keyword", "keyword text", 0.0, 0.8, matchedByVector: false)
        );
        var logger = new LoggerSpy<RetrievalEngine>();
        var engine = new RetrievalEngine(
            EmbeddingGeneratorDouble.Create().Generator, store.Store,
            new ReRanker(ChatClientDouble.Create().Client, NullLogger<ReRanker>.Instance),
            new RetrievalSettings(), logger
        );

        // Act
        await engine.RetrieveAsync("question", CancellationToken.None);

        // Assert
        Assert.DoesNotContain(
            logger.Entries, e => e.Message.Contains("bypassed", StringComparison.OrdinalIgnoreCase)
        );
    }

    [Fact]
    public async Task RetrieveAsync_TakesAtMostMaxContextChunks()
    {
        // Arrange
        var (engine, store, _) = Create(new RetrievalSettings { MaxContextChunks = 2 });
        store.ReturnFromHybridSearch(
            Result("a", "a", 0.9, 0.03),
            Result("b", "b", 0.8, 0.02),
            Result("c", "c", 0.7, 0.01)
        );

        // Act
        var top = await engine.RetrieveAsync("question", CancellationToken.None);

        // Assert
        Assert.Equal(2, top.Count);
        Assert.Equal(["a", "b"], top.Select(r => r.Id));
    }

    [Fact]
    public async Task RetrieveAsync_BlankQuestion_Throws()
    {
        // Arrange
        var (engine, _, _) = Create();

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentException>(
            () => engine.RetrieveAsync("   ", CancellationToken.None)
        );
    }
}
