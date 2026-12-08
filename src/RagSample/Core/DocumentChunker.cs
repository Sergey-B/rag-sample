using RagSample.Domain;

namespace RagSample.Core;

/// <summary>
/// Служит для разбиения загружаемы документов на чанки для последующей индексации в векторном storage.
/// Вызывается в IndexingEngine, на вход получает текст, возвращает список чанков.
/// </summary>
public class DocumentChunker
{
    private readonly int _chunkSize;
    private readonly int _chunkOverlap;

    public DocumentChunker(int chunkSize = 2000, int chunkOverlap = 200)
    {
        // An overlap >= size would seed each next chunk with the whole previous
        // one (or more), producing non-advancing, heavily duplicated chunks.
        if (chunkSize <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(chunkSize), chunkSize, "Chunk size must be positive."
            );
        }

        if (chunkOverlap < 0 || chunkOverlap >= chunkSize)
        {
            throw new ArgumentOutOfRangeException(
                nameof(chunkOverlap), chunkOverlap,
                "Chunk overlap must be non-negative and smaller than the chunk size."
            );
        }

        _chunkSize = chunkSize;
        _chunkOverlap = chunkOverlap;
    }

    public List<DocumentChunk> ChunkText(string text, string docId)
    {
        var chunks = new List<DocumentChunk>();
        var current = new List<string>(); // sentences of the chunk being built
        var length = 0;                   // rendered length of the current chunk

        foreach (var sentence in SplitIntoSentences(text))
        {
            // Close the current chunk once the next sentence no longer fits.
            if (current.Count > 0 && length + 1 + sentence.Length > _chunkSize)
            {
                chunks.Add(CreateChunk(docId, chunks.Count, current));

                // Seed the next chunk with the overlap tail of the closed one.
                current = OverlapTail(current);
                length = RenderedLength(current);
            }

            length += (current.Count == 0 ? 0 : 1) + sentence.Length;
            current.Add(sentence);
        }

        if (current.Count > 0)
        {
            chunks.Add(CreateChunk(docId, chunks.Count, current));
        }

        return chunks;
    }

    /// <summary>
    /// Longest suffix of the chunk whose joined length stays within the overlap
    /// budget; it becomes the prefix of the next chunk.
    /// </summary>
    private List<string> OverlapTail(List<string> sentences)
    {
        var tail = new List<string>();
        var length = 0;

        for (var i = sentences.Count - 1; i >= 0; i--)
        {
            var candidate = length + (tail.Count == 0 ? 0 : 1) + sentences[i].Length;
            if (candidate > _chunkOverlap)
            {
                break;
            }

            length = candidate;
            tail.Insert(0, sentences[i]);
        }

        return tail;
    }

    private static int RenderedLength(List<string> sentences)
        => sentences.Count == 0 ? 0 : sentences.Sum(s => s.Length) + sentences.Count - 1;

    /// <summary>
    /// Single owner of the chunk id convention lives in the domain:
    /// DocumentChunk.Create. See the migration in DocumentEmbeddingsSchema,
    /// which parses the same "{docId}-chunk-{index}" format.
    /// </summary>
    private static DocumentChunk CreateChunk(string docId, int chunkIndex, List<string> sentences)
        => DocumentChunk.Create(docId, chunkIndex, string.Join(' ', sentences).Trim());

    private static string[] SplitIntoSentences(string text)
    {
        // TrimEntries: a whitespace-only "sentence" (e.g. "   ") trims to an
        // empty string and is removed — whitespace-only input yields no chunks,
        // consistently with the empty-document handling in IndexingEngine.
        return text.Split(
            new[] { ". ", "! ", "? ", "\n\n" },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
        );
    }
}
