using System.Text.Json;
using Microsoft.Extensions.Logging;
using Npgsql;
using Pgvector;
using RagSample.Domain;

namespace RagSample.Storage;

public class PgVectorStore(
    NpgsqlDataSource dataSource, string fullTextLanguage, ILogger<PgVectorStore> logger
) : IVectorStore
{
    /// <summary>
    /// Atomically replaces all chunks of one document: deletes the previous
    /// version (including stale chunks with higher indices) and inserts
    /// the new ones in a single transaction — and a single round-trip:
    /// all chunks go in one batched statement, so indexing cost does not
    /// grow with the chunk count.
    /// </summary>
    public async Task UpsertDocumentAsync(
        string docId,
        IReadOnlyList<VectorEntry> entries,
        CancellationToken cancellationToken = default
    )
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken);

        await using var delete = connection.CreateCommand();
        delete.CommandText = "DELETE FROM document_embeddings WHERE doc_id = $1";
        delete.Transaction = tx;
        delete.Parameters.AddWithValue(docId);
        await delete.ExecuteNonQueryAsync(cancellationToken);

        // unnest expands five parallel arrays into rows: one round-trip for
        // the whole document, regardless of chunk count. Metadata is bound as
        // text[] (pre-serialized by the same JsonSerializer as before) and cast
        // to jsonb per row. With zero entries unnest yields no rows, so the
        // delete alone clears a previously indexed document.
        await using var insert = connection.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = """
            INSERT INTO document_embeddings (id, doc_id, text, embedding, metadata)
            SELECT id, doc_id, text, embedding, metadata::jsonb
            FROM unnest($1::text[], $2::text[], $3::text[], $4::vector[], $5::text[])
                 AS u(id, doc_id, text, embedding, metadata)
            ON CONFLICT (id) DO UPDATE SET
                doc_id = EXCLUDED.doc_id,
                text = EXCLUDED.text,
                embedding = EXCLUDED.embedding,
                metadata = EXCLUDED.metadata
            """;
        insert.Parameters.AddWithValue(entries.Select(e => e.Id).ToArray());
        insert.Parameters.AddWithValue(entries.Select(_ => docId).ToArray());
        insert.Parameters.AddWithValue(entries.Select(e => e.Text).ToArray());
        insert.Parameters.AddWithValue(entries.Select(e => new Vector(e.Embedding)).ToArray());
        insert.Parameters.AddWithValue(entries.Select(e => JsonSerializer.Serialize(e.Metadata)).ToArray());
        await insert.ExecuteNonQueryAsync(cancellationToken);

        await tx.CommitAsync(cancellationToken);

        logger.LogDebug(
            "Replaced {EntryCount} chunks for {DocId}", entries.Count, docId
        );
    }

    public async Task<List<VectorSearchResult>> HybridSearchAsync(
        float[] queryEmbedding,
        string queryText,
        int topK,
        CancellationToken cancellationToken = default
    )
    {
        await using var cmd = dataSource.CreateCommand(
            $"""
            WITH parsed AS (
                SELECT plainto_tsquery('{fullTextLanguage}', $2) AS tsq
            ),
            vector_results AS (
                SELECT id, text, metadata,
                       1 - (embedding <=> $1::vector) AS similarity,
                       row_number() OVER (ORDER BY embedding <=> $1::vector) AS rrf_rank
                FROM document_embeddings
                ORDER BY embedding <=> $1::vector
                LIMIT $3
            ),
            text_results AS (
                SELECT id, text, metadata,
                       row_number() OVER (ORDER BY ts_rank(text_tsv, parsed.tsq) DESC) AS rrf_rank
                FROM document_embeddings
                CROSS JOIN parsed
                WHERE text_tsv @@ parsed.tsq
                ORDER BY ts_rank(text_tsv, parsed.tsq) DESC
                LIMIT $3
            )
            SELECT id,
                   COALESCE(v.text, t.text) AS text,
                   COALESCE(v.metadata, t.metadata) AS metadata,
                   -- Pure cosine similarity: threshold filtering (minSimilarity)
                   -- must speak in similarity terms, not in fusion-score terms.
                   COALESCE(v.similarity, 0) AS similarity,
                   -- Reciprocal Rank Fusion (k = 60): rank-based fusion, so
                   -- heterogeneous scores need no calibration; unnormalized
                   -- ts_rank would be drowned by any fixed weight.
                   COALESCE(1.0 / (60 + v.rrf_rank), 0) +
                   COALESCE(1.0 / (60 + t.rrf_rank), 0) AS score,
                   -- Keyword-only matches have no cosine: flag them so the
                   -- similarity threshold does not drop the text branch.
                   v.id IS NOT NULL AS matched_by_vector
            FROM vector_results v
            FULL OUTER JOIN text_results t USING (id)
            ORDER BY score DESC
            LIMIT $3
            """
        );

        cmd.Parameters.AddWithValue(new Vector(queryEmbedding));
        cmd.Parameters.AddWithValue(queryText);
        cmd.Parameters.AddWithValue(topK);

        var results = new List<VectorSearchResult>();

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = reader.GetString(0);
            results.Add(
                new VectorSearchResult
                {
                    Id = id,
                    Text = reader.GetString(1),
                    Metadata = ReadMetadata(reader, id),
                    Similarity = reader.GetDouble(3),
                    Score = reader.GetDouble(4),
                    MatchedByVector = reader.GetBoolean(5),
                }
            );
        }

        return results;
    }

    /// <summary>
    /// Reads the nullable metadata column. Rows written outside the store API
    /// may hold NULL or non-string values; both degrade to an empty dictionary
    /// instead of crashing the whole query.
    /// </summary>
    private Dictionary<string, string> ReadMetadata(NpgsqlDataReader reader, string id)
    {
        if (reader.IsDBNull(2))
        {
            return new Dictionary<string, string>();
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(2))
                   ?? new Dictionary<string, string>();
        }
        catch (JsonException)
        {
            logger.LogWarning(
                "Chunk {ChunkId} has metadata that is not a string map; treating it as empty", id
            );
            return new Dictionary<string, string>();
        }
    }
}
