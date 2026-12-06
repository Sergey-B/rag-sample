using Microsoft.Extensions.Logging;

namespace RagSample.Tests.Retrieval;

public class ReRankerTests
{
    private static VectorSearchResult Result(string id, string text) => new()
    {
        Id = id,
        Text = text,
        Metadata = new Dictionary<string, string>(),
        Similarity = 0.5,
        Score = 0.5,
    };

    private static (ReRanker ReRanker, ChatClientDouble Chat, LoggerSpy<ReRanker> Logger) Create()
    {
        var chat = ChatClientDouble.Create();
        var logger = new LoggerSpy<ReRanker>();
        return (new ReRanker(chat.Client, logger), chat, logger);
    }

    [Fact]
    public async Task ReRankAsync_ValidScores_OrdersByScoreDescending()
    {
        // Arrange
        var (reranker, chat, logger) = Create();
        chat.ResponseText = """{"Scores": [0.2, 0.9]}""";
        var candidates = new List<VectorSearchResult>
        {
            Result("first", "first text"),
            Result("second", "second text"),
        };

        // Act
        var ranked = await reranker.ReRankAsync("query", candidates, CancellationToken.None);

        // Assert
        Assert.Equal(["second", "first"], ranked.Select(r => r.Id));
    }

    [Fact]
    public async Task ReRankAsync_ScoreCountMismatch_FallsBackToOriginalOrder()
    {
        // Arrange
        var (reranker, chat, logger) = Create();
        chat.ResponseText = """{"Scores": [0.9]}"""; // two candidates, one score
        var candidates = new List<VectorSearchResult>
        {
            Result("first", "first text"),
            Result("second", "second text"),
        };

        // Act
        var ranked = await reranker.ReRankAsync("query", candidates, CancellationToken.None);

        // Assert: fallback keeps the hybrid (RRF) ordering.
        Assert.Equal(["first", "second"], ranked.Select(r => r.Id));
    }

    [Fact]
    public async Task ReRankAsync_NoCandidates_ReturnsInputUnchanged()
    {
        // Arrange
        var (reranker, _, _) = Create();
        var candidates = new List<VectorSearchResult>();

        // Act
        var ranked = await reranker.ReRankAsync("query", candidates, CancellationToken.None);

        // Assert
        Assert.Empty(ranked);
    }

    [Fact]
    public async Task ReRankAsync_UnparseableReply_FallsBackToOriginalOrder()
    {
        // Arrange
        var (reranker, chat, logger) = Create();
        chat.FailParsing();
        var candidates = new List<VectorSearchResult>
        {
            Result("first", "first text"),
            Result("second", "second text"),
        };

        // Act
        var ranked = await reranker.ReRankAsync("query", candidates, CancellationToken.None);

        // Assert: fallback keeps the hybrid (RRF) ordering.
        Assert.Equal(["first", "second"], ranked.Select(r => r.Id));
    }

    [Fact]
    public async Task ReRankAsync_UnparseableReply_LogsWarning()
    {
        // Arrange
        var (reranker, chat, logger) = Create();
        chat.FailParsing();
        var candidates = new List<VectorSearchResult>
        {
            Result("first", "first text"),
            Result("second", "second text"),
        };

        // Act
        await reranker.ReRankAsync("query", candidates, CancellationToken.None);

        // Assert: the degradation must be visible in the logs.
        var warning = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("fell back", warning.Message);
    }

    [Fact]
    public async Task ReRankAsync_ScoreCountMismatch_LogsWarning()
    {
        // Arrange
        var (reranker, chat, logger) = Create();
        chat.ResponseText = """{"Scores": [0.9]}"""; // two candidates, one score
        var candidates = new List<VectorSearchResult>
        {
            Result("first", "first text"),
            Result("second", "second text"),
        };

        // Act
        await reranker.ReRankAsync("query", candidates, CancellationToken.None);

        // Assert: the degradation must be visible in the logs.
        var warning = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("fell back", warning.Message);
    }
}
