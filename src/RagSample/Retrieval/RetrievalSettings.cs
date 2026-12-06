using Microsoft.Extensions.Configuration;

namespace RagSample.Retrieval;

/// <summary>
/// Retrieval knobs consumed by <see cref="RetrievalEngine"/>. Created via
/// <see cref="FromConfiguration"/>: every key is bound from appsettings.json
/// and validated — invalid configuration fails the startup, not the requests.
/// </summary>
public sealed class RetrievalSettings
{
    /// <summary>
    /// Minimum cosine similarity for a chunk to reach the answer context.
    /// Applied AFTER re-ranking as the last safety net — but only to vector
    /// matches: keyword-only hybrid matches have no cosine and always bypass
    /// this threshold by design (see <see cref="VectorSearchResult.MatchedByVector"/>).
    /// </summary>
    public double MinSimilarity { get; init; }

    /// <summary>Hybrid search pool size handed to the re-ranker.</summary>
    public int CandidatePoolSize { get; init; } = 20;

    /// <summary>Maximum number of chunks in the answer context.</summary>
    public int MaxContextChunks { get; init; } = 5;

    public static RetrievalSettings FromConfiguration(IConfiguration configuration) => new()
    {
        MinSimilarity = ValidateMinSimilarity(
            configuration.GetValue<double?>("Rag:MinSimilarity") ?? 0.0
        ),
        CandidatePoolSize = ValidatePositive(
            configuration.GetValue<int?>("Rag:CandidatePoolSize") ?? 20, "Rag:CandidatePoolSize"
        ),
        MaxContextChunks = ValidatePositive(
            configuration.GetValue<int?>("Rag:MaxContextChunks") ?? 5, "Rag:MaxContextChunks"
        ),
    };

    private static double ValidateMinSimilarity(double minSimilarity)
        => minSimilarity is >= 0.0 and <= 1.0
            ? minSimilarity
            : throw new InvalidOperationException(
                $"Rag:MinSimilarity is a cosine similarity and must be within [0, 1], got {minSimilarity}."
            );

    private static int ValidatePositive(int value, string key)
        => value > 0
            ? value
            : throw new InvalidOperationException($"{key} must be positive, got {value}.");
}
