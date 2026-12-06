// IVectorStore and DocumentChunker here are our own types (defined below),
// not the abstractions from Microsoft.Extensions.VectorData
using Microsoft.Extensions.AI;

public class RagPipeline
{
    private readonly IEmbeddingGenerator<string, Embedding<float>> _embedder;
    private readonly IChatClient _chatClient;
    private readonly IVectorStore _vectorStore;
    private readonly DocumentChunker _chunker;
    private readonly ReRanker _reranker;

    public RagPipeline(
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        IChatClient chatClient,
        IVectorStore vectorStore,
        DocumentChunker chunker,
        ReRanker reranker
    )
    {
        _embedder = embedder;
        _chatClient = chatClient;
        _vectorStore = vectorStore;
        _chunker = chunker;
        _reranker = reranker;
    }

    public async Task IndexDocumentAsync(Document document, CancellationToken cancellationToken)
    {
        var chunks = _chunker.ChunkText(document.Content, document.DocId);

        // Empty document: no embedding call (the OpenAI SDK rejects empty input),
        // but still replace the stored chunks so a previously indexed version is cleared.
        if (chunks.Count == 0)
        {
            await _vectorStore.UpsertDocumentAsync(document.DocId, [], cancellationToken);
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
                        ["docId"] = document.DocId,
                        ["chunkIndex"] = chunk.ChunkIndex.ToString(),
                    },
                }
            );
        }

        await _vectorStore.UpsertDocumentAsync(document.DocId, entries, cancellationToken);
    }

    public async Task<RagResponse> QueryAsync(
        string question, double minSimilarity, CancellationToken cancellationToken
    )
    {
        // Step 1: Generate embedding for the question
        ReadOnlyMemory<float> queryVector = await _embedder.GenerateVectorAsync(question, cancellationToken: cancellationToken);

        // Step 2: Retrieve candidates (semantic + keyword) and drop weak matches
        var candidates = await _vectorStore.HybridSearchAsync(queryVector.ToArray(), question, topK: 10, cancellationToken);
        var relevant = candidates.Where(c => c.Similarity >= minSimilarity).ToList();

        // Step 3: Re-rank candidates by relevance to the question
        relevant = await _reranker.ReRankAsync(question, relevant, cancellationToken);
        var top = relevant.Take(5).ToList();

        // Step 4: Generate response with context
        var context = string.Join("\n\n", top.Select(d => d.Text));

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

        return new RagResponse
        {
            Answer = response.Text,
            Sources = top
                .Select(d => new SourceReference
                {
                    DocumentName = d.Metadata.GetValueOrDefault("source", string.Empty),
                    ChunkIndex = int.TryParse(d.Metadata.GetValueOrDefault("chunkIndex"), out var index) ? index : 0,
                    Relevance = d.Similarity,
                })
                .ToList(),
        };
    }
}
