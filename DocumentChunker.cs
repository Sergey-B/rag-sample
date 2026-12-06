using System.Text;

public class DocumentChunker
{
    private readonly int _chunkSize;
    private readonly int _chunkOverlap;

    public DocumentChunker(int chunkSize = 2000, int chunkOverlap = 200)
    {
        _chunkSize = chunkSize;
        _chunkOverlap = chunkOverlap;
    }

    public List<DocumentChunk> ChunkText(string text, string sourceId)
    {
        var chunks = new List<DocumentChunk>();
        var sentences = SplitIntoSentences(text);

        var currentChunk = new StringBuilder();
        var chunkIndex = 0;
        var overlapBuffer = new Queue<string>();

        foreach (var sentence in sentences)
        {
            if (currentChunk.Length + sentence.Length > _chunkSize && currentChunk.Length > 0)
            {
                chunks.Add(
                    new DocumentChunk
                    {
                        Id = $"{sourceId}-chunk-{chunkIndex}",
                        Text = currentChunk.ToString().Trim(),
                        SourceId = sourceId,
                        ChunkIndex = chunkIndex,
                    }
                );

                chunkIndex++;

                // Keep overlap text for the next chunk
                currentChunk.Clear();
                foreach (var overlapSentence in overlapBuffer)
                {
                    currentChunk.Append(overlapSentence).Append(' ');
                }
            }

            currentChunk.Append(sentence).Append(' ');

            overlapBuffer.Enqueue(sentence);
            while (string.Join(" ", overlapBuffer).Length > _chunkOverlap)
            {
                overlapBuffer.Dequeue();
            }
        }

        if (currentChunk.Length > 0)
        {
            chunks.Add(
                new DocumentChunk
                {
                    Id = $"{sourceId}-chunk-{chunkIndex}",
                    Text = currentChunk.ToString().Trim(),
                    SourceId = sourceId,
                    ChunkIndex = chunkIndex,
                }
            );
        }

        return chunks;
    }

    private static string[] SplitIntoSentences(string text)
    {
        return text.Split(
            new[] { ". ", "! ", "? ", "\n\n" },
            StringSplitOptions.RemoveEmptyEntries
        );
    }
}
