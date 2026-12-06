using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using RagSample.Domain;
using RagSample.Storage;

namespace RagSample.Retrieval;

/// <summary>
/// Retrieval phase: embed the question → hybrid search → re-rank → apply the
/// similarity threshold → select the top chunks for the answer context.
/// </summary>
public class RetrievalEngine(
    IEmbeddingGenerator<string, Embedding<float>> embedder,
    IVectorStore vectorStore,
    ReRanker reranker,
    RetrievalSettings settings,
    ILogger<RetrievalEngine> logger
)
{
    public async Task<List<VectorSearchResult>> RetrieveAsync(
        string question, CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrWhiteSpace(question))
        {
            throw new ArgumentException("Question must not be empty.", nameof(question));
        }

        var queryEmbedding = await embedder.GenerateVectorAsync(
            question, cancellationToken: cancellationToken
        );

        // A wide candidate pool (semantic + keyword) goes to the re-ranker as is.
        var candidates = await vectorStore.HybridSearchAsync(
            queryEmbedding.ToArray(), question, settings.CandidatePoolSize, cancellationToken
        );
        logger.LogDebug(
            "Retrieved {CandidateCount} hybrid candidates for: {Question}", candidates.Count, question
        );

        // Re-rank BEFORE the threshold: a strict minSimilarity must not starve
        // the re-ranker. The threshold is applied below, as the last safety net.
        var reranked = await reranker.ReRankAsync(question, candidates, cancellationToken);

        // Similarity is the pure cosine value, so the threshold keeps its usual
        // meaning for vector matches. Keyword-only candidates have no cosine
        // (Similarity = 0), so the threshold must not discard them — that would
        // silently reduce hybrid search to its vector branch.
        // Keyword-only matches have no cosine to threshold, so a strict
        // MinSimilarity never applies to them. That is by design (a threshold
        // must not silently collapse hybrid search to its vector branch), but
        // it also weakens the safety net — surface it so operators can see
        // when keyword-only candidates pass a strict threshold.
        if (settings.MinSimilarity > 0)
        {
            var bypassed = reranked.Count(c => !c.MatchedByVector && c.Similarity < settings.MinSimilarity);
            if (bypassed > 0)
            {
                logger.LogInformation(
                    "{BypassedCount} keyword-only candidate(s) bypassed the similarity threshold {MinSimilarity}",
                    bypassed, settings.MinSimilarity
                );
            }
        }

        var top = reranked
            .Where(c => !c.MatchedByVector || c.Similarity >= settings.MinSimilarity)
            .Take(settings.MaxContextChunks)
            .ToList();

        logger.LogDebug(
            "{TopCount}/{CandidateCount} candidates passed the similarity threshold {MinSimilarity}",
            top.Count, reranked.Count, settings.MinSimilarity
        );

        return top;
    }
}
