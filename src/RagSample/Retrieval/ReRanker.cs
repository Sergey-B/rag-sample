using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using RagSample.Domain;

namespace RagSample.Retrieval;

public class ReRanker
{
    private readonly IChatClient _chatClient;
    private readonly ILogger<ReRanker> _logger;

    public ReRanker(IChatClient chatClient, ILogger<ReRanker> logger)
    {
        _chatClient = chatClient;
        _logger = logger;
    }

    public async Task<List<VectorSearchResult>> ReRankAsync(
        string query,
        List<VectorSearchResult> candidates,
        CancellationToken cancellationToken = default
    )
    {
        if (candidates.Count == 0)
        {
            return candidates;
        }

        var prompt = $"""
            Given the query: "{query}"

            Rate each document's relevance from 0.0 to 1.0:
            {string.Join("\n", candidates.Select((c, i) =>
                $"Document {i}: {c.Text[..Math.Min(200, c.Text.Length)]}"))}
            """;

        ChatResponse<ReRankScores> response;
        double[]? scores;
        // The narrow catch is intentional: fallback is only appropriate when
        // the model replied in the wrong FORMAT (JsonException, verified
        // empirically for M.E.AI structured output). Transport and SDK failures
        // must surface as 500s, not silently degrade into an un-re-ranked answer.
        try
        {
            // Structured output: the SDK enforces the JSON schema and does the parsing,
            // so a code-fenced or malformed reply is far less likely.
            response = await _chatClient.GetResponseAsync<ReRankScores>(
                prompt, cancellationToken: cancellationToken
            );

            // Parsing happens lazily inside .Result — it must stay inside the try block,
            // otherwise an unparseable reply escapes as an unhandled JsonException.
            scores = response.Result?.Scores;
        }
        catch (JsonException)
        {
            // The model returned something that is not the expected JSON:
            // fall back to the original hybrid (RRF) ordering.
            _logger.LogWarning("Re-ranker fell back to hybrid (RRF) ordering: unparseable model reply");
            return candidates;
        }
        if (scores is null || scores.Length != candidates.Count)
        {
            // Incomplete or mismatched rating: fall back to the original ordering.
            _logger.LogWarning(
                "Re-ranker fell back to hybrid (RRF) ordering: got {ScoreCount} scores for {CandidateCount} candidates",
                scores?.Length ?? 0, candidates.Count
            );
            return candidates;
        }

        return candidates
            .Zip(scores, (doc, score) => (doc, score))
            .OrderByDescending(x => x.score)
            .Select(x => x.doc)
            .ToList();
    }

    [Description("Relevance scores for each candidate document, in the same order the documents were listed in the prompt")]
    public sealed record ReRankScores(double[] Scores);
}
