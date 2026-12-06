using RagSample.Domain;
using RagSample.Retrieval;

namespace RagSample.Core;

/// <summary>
/// Use-case facade over the indexing, retrieval and answer phases.
/// Public surface is stable: the phase engines behind it may evolve freely.
/// </summary>
public class RagPipeline(
    IndexingEngine indexing,
    RetrievalEngine retrieval,
    AnswerComposer answers
)
{
    public Task IndexDocumentAsync(Document document, CancellationToken cancellationToken)
        => indexing.IndexAsync(document, cancellationToken);

    public async Task<RagResponse> QueryAsync(string question, CancellationToken cancellationToken)
    {
        // The blank-question guard lives in RetrievalEngine (its input contract),
        // so direct engine consumers get the same validation.
        var top = await retrieval.RetrieveAsync(question, cancellationToken);

        // Nothing retrieved: the grounded prompt would only let the model echo
        // its "no information" fallback, so skip the LLM round-trip entirely.
        if (top.Count == 0)
        {
            return new RagResponse(AnswerComposer.NoContextAnswer, []);
        }

        return await answers.ComposeAsync(question, top, cancellationToken);
    }
}
