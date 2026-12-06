using System.Text.Json;
using Npgsql;
using Pgvector;

public class PgVectorStore : IVectorStore
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly int _embeddingDimensions;

    public PgVectorStore(NpgsqlDataSource dataSource, int embeddingDimensions)
    {
        _dataSource = dataSource;
        _embeddingDimensions = embeddingDimensions;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var cmd = _dataSource.CreateCommand(
            $"""
            CREATE EXTENSION IF NOT EXISTS vector;

            CREATE TABLE IF NOT EXISTS document_embeddings (
                id TEXT PRIMARY KEY,
                source_id TEXT,
                text TEXT NOT NULL,
                embedding vector({_embeddingDimensions}),
                metadata JSONB,
                created_at TIMESTAMPTZ DEFAULT NOW()
            );

            -- For databases created before source_id existed: add the column
            -- and backfill it from the "-chunk-N" suffix of id.
            ALTER TABLE document_embeddings ADD COLUMN IF NOT EXISTS source_id TEXT;
            UPDATE document_embeddings
            SET source_id = regexp_replace(id, '-chunk-\d+$', '')
            WHERE source_id IS NULL;

            CREATE INDEX IF NOT EXISTS idx_embeddings_source
                ON document_embeddings (source_id);

            CREATE INDEX IF NOT EXISTS idx_embeddings_hnsw
                ON document_embeddings
                USING hnsw (embedding vector_cosine_ops);
            """
        );

        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Atomically replaces all chunks of one source: deletes the previous
    /// version (including stale chunks with higher indices) and inserts
    /// the new ones in a single transaction.
    /// </summary>
    public async Task UpsertDocumentAsync(
        string sourceId,
        IReadOnlyList<VectorEntry> entries,
        CancellationToken cancellationToken = default
    )
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken);

        await using var delete = connection.CreateCommand();
        delete.CommandText = "DELETE FROM document_embeddings WHERE source_id = $1";
        delete.Transaction = tx;
        delete.Parameters.AddWithValue(sourceId);
        await delete.ExecuteNonQueryAsync(cancellationToken);

        foreach (var entry in entries)
        {
            await using var cmd = BuildUpsertCommand(connection, entry, sourceId);
            cmd.Transaction = tx;
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
    }

    public async Task<List<VectorSearchResult>> SearchAsync(
        float[] queryEmbedding, int topK = 5,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = _dataSource.CreateCommand(
            """
            SELECT id, text, metadata,
                   1 - (embedding <=> $1::vector) as similarity
            FROM document_embeddings
            ORDER BY embedding <=> $1::vector
            LIMIT $2
            """
        );

        cmd.Parameters.AddWithValue(new Vector(queryEmbedding));
        cmd.Parameters.AddWithValue(topK);

        var results = new List<VectorSearchResult>();

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(
                new VectorSearchResult
                {
                    Id = reader.GetString(0),
                    Text = reader.GetString(1),
                    Metadata = JsonSerializer.Deserialize<Dictionary<string, string>>(
                        reader.GetString(2)
                    )!,
                    Similarity = reader.GetDouble(3),
                }
            );
        }

        return results;
    }

    public async Task<List<VectorSearchResult>> HybridSearchAsync(
        float[] queryEmbedding,
        string queryText,
        int topK = 5,
        CancellationToken cancellationToken = default
    )
    {
        await using var cmd = _dataSource.CreateCommand(
            """
            WITH vector_results AS (
                SELECT id, text, metadata,
                       1 - (embedding <=> $1::vector) as vector_score
                FROM document_embeddings
                ORDER BY embedding <=> $1::vector
                LIMIT $3
            ),
            text_results AS (
                SELECT id, text, metadata,
                       ts_rank(to_tsvector('english', text),
                               plainto_tsquery('english', $2)) as text_score
                FROM document_embeddings
                WHERE to_tsvector('english', text) @@
                      plainto_tsquery('english', $2)
                ORDER BY text_score DESC
                LIMIT $3
            )
            SELECT COALESCE(v.id, t.id) as id,
                   COALESCE(v.text, t.text) as text,
                   COALESCE(v.metadata, t.metadata) as metadata,
                   COALESCE(v.vector_score, 0) * 0.7 +
                   COALESCE(t.text_score, 0) * 0.3 as combined_score
            FROM vector_results v
            FULL OUTER JOIN text_results t ON v.id = t.id
            ORDER BY combined_score DESC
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
            results.Add(
                new VectorSearchResult
                {
                    Id = reader.GetString(0),
                    Text = reader.GetString(1),
                    Metadata = JsonSerializer.Deserialize<Dictionary<string, string>>(
                        reader.GetString(2)
                    )!,
                    Similarity = reader.GetDouble(3),
                }
            );
        }

        return results;
    }

    private NpgsqlCommand BuildUpsertCommand(
        NpgsqlConnection connection, VectorEntry entry, string sourceId
    )
    {
        var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO document_embeddings (id, source_id, text, embedding, metadata)
            VALUES ($1, $2, $3, $4::vector, $5::jsonb)
            ON CONFLICT (id) DO UPDATE SET
                source_id = EXCLUDED.source_id,
                text = EXCLUDED.text,
                embedding = EXCLUDED.embedding,
                metadata = EXCLUDED.metadata
            """;

        cmd.Parameters.AddWithValue(entry.Id);
        cmd.Parameters.AddWithValue(sourceId);
        cmd.Parameters.AddWithValue(entry.Text);
        cmd.Parameters.AddWithValue(new Vector(entry.Embedding));
        cmd.Parameters.AddWithValue(JsonSerializer.Serialize(entry.Metadata));

        return cmd;
    }
}
