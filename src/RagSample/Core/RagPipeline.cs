using RagSample.Domain;
using RagSample.Retrieval;

namespace RagSample.Core;

/// <summary>
/// RagPipeline вызывается API методами и является фасадом для:
/// - IndexingEngine (индексация чанков)
/// - RetrievalEngine (поиск)
/// - AnswerComposer (отвечает за подготовку ответа).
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
