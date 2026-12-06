using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using RagSample.Domain;
using RagSample.Storage;

namespace RagSample.Core;

/// <summary>
/// Indexing phase: chunk → batch embed → atomically replace stored chunks.
/// </summary>
public class IndexingEngine(
    DocumentChunker chunker,
    IEmbeddingGenerator<string, Embedding<float>> embedder,
    IVectorStore vectorStore,
    ILogger<IndexingEngine> logger
)
{
    public async Task IndexAsync(Document document, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);

        if (string.IsNullOrWhiteSpace(document.DocId))
        {
            throw new ArgumentException("Document DocId must not be empty.", nameof(document));
        }

        ArgumentNullException.ThrowIfNull(document.Content);

        var chunks = chunker.ChunkText(document.Content, document.DocId);

        // Empty document: no embedding call (the OpenAI SDK rejects empty input),
        // but still replace the stored chunks so a previously indexed version is cleared.
        if (chunks.Count == 0)
        {
            logger.LogInformation(
                "Document {DocId} has no chunks; clearing its previous version", document.DocId
            );
            await vectorStore.UpsertDocumentAsync(document.DocId, [], cancellationToken);
            return;
        }

        var embeddings = await embedder.GenerateAsync(
            chunks.Select(c => c.Text).ToArray(), cancellationToken: cancellationToken
        );

        // A misbehaving provider must not silently truncate the document:
        // Zip would stop at the shorter sequence and re-index it incomplete.
        if (embeddings.Count != chunks.Count)
        {
            throw new InvalidOperationException(
                $"Embedding generator returned {embeddings.Count} vectors for {chunks.Count} chunks. " +
                "Aborting to avoid silently indexing an incomplete document."
            );
        }

        var entries = chunks
            .Zip(embeddings)
            .Select(pair => VectorEntry.FromChunk(
                document, pair.First, pair.Second.Vector.ToArray()))
            .ToList();

        await vectorStore.UpsertDocumentAsync(document.DocId, entries, cancellationToken);

        logger.LogInformation(
            "Indexed {ChunkCount} chunks for {DocId}", entries.Count, document.DocId
        );
    }

}
