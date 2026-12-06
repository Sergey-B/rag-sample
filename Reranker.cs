using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.AI;

public class ReRanker
{
    private readonly IChatClient _chatClient;

    public ReRanker(IChatClient chatClient)
    {
        _chatClient = chatClient;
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
        try
        {
            // Structured output: the SDK enforces the JSON schema and does the parsing,
            // so a code-fenced or malformed reply is far less likely.
            response = await _chatClient.GetResponseAsync<ReRankScores>(
                prompt, cancellationToken: cancellationToken
            );
        }
        catch (JsonException)
        {
            // The model returned something that is not the expected JSON:
            // fall back to the original (similarity) ordering.
            return candidates;
        }

        var scores = response.Result?.Scores;
        if (scores is null || scores.Length != candidates.Count)
        {
            // Incomplete or mismatched rating: fall back to the original ordering.
            return candidates;
        }

        return candidates
            .Zip(scores, (doc, score) => (doc, score))
            .OrderByDescending(x => x.score)
            .Select(x => x.doc)
            .ToList();
    }
}

[Description("Relevance scores for each candidate document, in the same order the documents were listed in the prompt")]
public sealed record ReRankScores(double[] Scores);
