// IVectorStore and DocumentChunker here are our own types (defined below),
// not the abstractions from Microsoft.Extensions.VectorData
using Microsoft.Extensions.AI;

public class RagPipeline
{
    private readonly IEmbeddingGenerator<string, Embedding<float>> _embedder;
    private readonly IChatClient _chatClient;
    private readonly IVectorStore _vectorStore;
    private readonly DocumentChunker _chunker;

    public RagPipeline(
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        IChatClient chatClient,
        IVectorStore vectorStore,
        DocumentChunker chunker
    )
    {
        _embedder = embedder;
        _chatClient = chatClient;
        _vectorStore = vectorStore;
        _chunker = chunker;
    }

    public async Task IndexDocumentAsync(Document document, CancellationToken cancellationToken)
    {
        var chunks = _chunker.ChunkText(document.Content, document.FileName);

        // Empty document: no embedding call (the OpenAI SDK rejects empty input),
        // but still replace the stored chunks so a previously indexed version is cleared.
        if (chunks.Count == 0)
        {
            await _vectorStore.UpsertDocumentAsync(document.FileName, [], cancellationToken);
            return;
        }

        var embeddings = await _embedder.GenerateAsync(
            chunks.Select(c => c.Text).ToArray(), cancellationToken: cancellationToken
        );

        var entries = new List<VectorEntry>(chunks.Count);
        foreach (var (chunk, embedding) in chunks.Zip(embeddings))
        {
            entries.Add(
                new VectorEntry
                {
                    Id = chunk.Id,
                    Text = chunk.Text,
                    Embedding = embedding.Vector.ToArray(),
                    Metadata = new Dictionary<string, string>
                    {
                        ["source"] = document.FileName,
                        ["chunkIndex"] = chunk.ChunkIndex.ToString(),
                    },
                }
            );
        }

        await _vectorStore.UpsertDocumentAsync(document.FileName, entries, cancellationToken);
    }

    public async Task<string> QueryAsync(string question, CancellationToken cancellationToken)
    {
        // Step 1: Generate embedding for the question
        ReadOnlyMemory<float> queryVector = await _embedder.GenerateVectorAsync(question, cancellationToken: cancellationToken);

        // Step 2: Find relevant documents
        var relevantDocs = await _vectorStore.SearchAsync(queryVector.ToArray(), topK: 5, cancellationToken);

        // Step 3: Generate response with context
        var context = string.Join("\n\n", relevantDocs.Select(d => d.Text));

        var messages = new List<ChatMessage>
        {
            new(
                ChatRole.System,
                $"""
                Answer the user's question based ONLY on the following context.
                If the answer is not in the context, say "I don't have information
                about that in my knowledge base."

                Context:
                {context}
                """
            ),
            new(ChatRole.User, question),
        };

        var response = await _chatClient.GetResponseAsync(messages, cancellationToken: cancellationToken);
        return response.Text;
    }
}
