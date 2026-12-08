using Microsoft.Extensions.AI;
using RagSample.Domain;

namespace RagSample.Core;

/// <summary>
/// Answer phase: build the grounded prompt from the selected chunks, call the
/// chat model, assemble the response with source references.
/// 
/// Подготавливает ответ на основе результатов векторного поиска, вызывается в RagPipeline в ответ на API запрос.
/// </summary>
public class AnswerComposer(IChatClient chatClient)
{
    /// <summary>
    /// Reply used when retrieval found no context. Shared between the grounded
    /// prompt (as the model's instruction) and the no-retrieval short-circuit in
    /// <see cref="RagPipeline"/>, so the user sees the same reply either way.
    /// </summary>
    public const string NoContextAnswer = "I don't have information about that in my knowledge base.";

    /// <summary>
    /// Composes the grounded answer. An empty <paramref name="top"/> is a normal
    /// input here — it still goes through the grounded prompt (the system
    /// instruction makes the model answer "no information"). RagPipeline owns
    /// the LLM-free short-circuit for that case and calls this composer only
    /// when something was retrieved; keep direct callers in mind if the
    /// pipeline entry points grow.
    /// </summary>
    public async Task<RagResponse> ComposeAsync(
        string question, IReadOnlyList<VectorSearchResult> top, CancellationToken cancellationToken
    )
    {
        var context = string.Join("\n\n", top.Select(d => d.Text));

        var messages = new List<ChatMessage>
        {
            new(
                ChatRole.System,
                $"""
                Answer the user's question based ONLY on the following context.
                If the answer is not in the context, say "{NoContextAnswer}"

                Context:
                {context}
                """
            ),
            new(ChatRole.User, question),
        };

        var response = await chatClient.GetResponseAsync(messages, cancellationToken: cancellationToken);
        return new RagResponse(response.Text, top.Select(SourceReference.From).ToList());
    }

}
