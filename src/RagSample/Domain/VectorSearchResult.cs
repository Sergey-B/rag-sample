namespace RagSample.Domain;

public class VectorSearchResult
{
    public required string Id { get; init; }
    public required string Text { get; init; }
    public required Dictionary<string, string> Metadata { get; init; }

    /// <summary>
    /// Pure cosine similarity (1 = identical direction). Threshold filtering
    /// (e.g. a minimum-similarity setting) must use this value.
    /// </summary>
    public required double Similarity { get; init; }

    /// <summary>
    /// True when the candidate came from the vector branch of hybrid search.
    /// A keyword-only match has no cosine similarity (Similarity stays 0) and
    /// must not be dropped by a similarity threshold.
    /// </summary>
    public bool MatchedByVector { get; init; } = true;

    /// <summary>
    /// Ranking score used to order results: equals Similarity in plain search,
    /// and the Reciprocal Rank Fusion score (1/(60+rank_v) + 1/(60+rank_t),
    /// k = 60) in hybrid search. Lives on a rank-based scale, far below the
    /// cosine similarity — never threshold against it.
    /// </summary>
    public required double Score { get; init; }
}
