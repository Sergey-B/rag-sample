using System.Globalization;
using System.Text.RegularExpressions;
using Npgsql;

namespace RagSample.Storage;

/// <summary>
/// Owns the DDL for document_embeddings: creates the pgvector extension,
/// applies idempotent migrations, and guards against embedding-dimension drift.
/// Called once at startup; the data access lives in <see cref="PgVectorStore"/>.
/// </summary>
public class DocumentEmbeddingsSchema(
    NpgsqlDataSource dataSource,
    EmbeddingSettings embeddingSettings,
    FullTextSettings fullTextSettings
)
{
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var createExtension = dataSource.CreateCommand(
            "CREATE EXTENSION IF NOT EXISTS vector"
        );
        await createExtension.ExecuteNonQueryAsync(cancellationToken);

        // Fail fast when the configured dictionary does not exist in this
        // PostgreSQL instance — with a message that names the config key.
        await using var probe = dataSource.CreateCommand(
            $"""SELECT to_tsvector('{fullTextSettings.Language}', 'probe')"""
        );
        try
        {
            await probe.ExecuteScalarAsync(cancellationToken);
        }
        catch (PostgresException ex)
        {
            throw new InvalidOperationException(
                $"Rag:FullTextLanguage '{fullTextSettings.Language}' is not a valid " +
                $"PostgreSQL text-search dictionary ({ex.MessageText}).",
                ex
            );
        }

        // Fail fast when the existing table was created with a different
        // embedding dimension: CREATE TABLE IF NOT EXISTS would silently skip
        // it and every insert would fail at runtime with an obscure error.
        await using var check = dataSource.CreateCommand(
            """
            -- to_regclass (unlike the ::regclass cast) returns NULL for a
            -- missing table, so a fresh database yields no rows here.
            SELECT format_type(atttypid, atttypmod)
            FROM pg_attribute
            WHERE attrelid = to_regclass('document_embeddings')
              AND attname = 'embedding'
            """
        );
        var existingType = await check.ExecuteScalarAsync(cancellationToken);
        if (existingType is string formattedType
            && ParseVectorDimension(formattedType) is int existingDimension
            && existingDimension != embeddingSettings.Dimensions)
        {
            throw new InvalidOperationException(
                $"document_embeddings.embedding is vector({existingDimension}), " +
                $"but vector({embeddingSettings.Dimensions}) is configured. " +
                "Changing embedding dimensions requires dropping the table and re-indexing all documents."
            );
        }

        await using var cmd = dataSource.CreateCommand(
            $$"""
            CREATE TABLE IF NOT EXISTS document_embeddings (
                id TEXT PRIMARY KEY,
                doc_id TEXT NOT NULL,
                text TEXT NOT NULL,
                embedding vector({{embeddingSettings.Dimensions}}),
                metadata JSONB NOT NULL DEFAULT '{}'::jsonb,
                created_at TIMESTAMPTZ DEFAULT NOW()
            );

            -- Migration: the column was named source_id in earlier versions.
            DO $$
            BEGIN
                IF EXISTS (
                    SELECT 1 FROM information_schema.columns
                    WHERE table_name = 'document_embeddings'
                      AND column_name = 'source_id'
                ) THEN
                    ALTER TABLE document_embeddings RENAME COLUMN source_id TO doc_id;
                END IF;
            END $$;

            -- Fill in doc_id for rows created before the column existed:
            -- it is the id without the "-chunk-N" suffix.
            UPDATE document_embeddings
            SET doc_id = regexp_replace(id, '-chunk-\d+$', '')
            WHERE doc_id IS NULL;

            -- Materialized tsvector + GIN index so the keyword branch of hybrid
            -- search does not recompute to_tsvector for every row on every query.
            -- The dictionary comes from configuration; a later start with a
            -- different language rebuilds the column (see the check below).
            ALTER TABLE document_embeddings ADD COLUMN IF NOT EXISTS text_tsv tsvector
                GENERATED ALWAYS AS (to_tsvector('{{fullTextSettings.Language}}', text)) STORED;
            CREATE INDEX IF NOT EXISTS idx_embeddings_tsv
                ON document_embeddings USING gin (text_tsv);

            DROP INDEX IF EXISTS idx_embeddings_source;
            CREATE INDEX IF NOT EXISTS idx_embeddings_doc
                ON document_embeddings (doc_id);

            CREATE INDEX IF NOT EXISTS idx_embeddings_hnsw
                ON document_embeddings
                USING hnsw (embedding vector_cosine_ops);
            """
        );

        await cmd.ExecuteNonQueryAsync(cancellationToken);

        // Rebuild the generated column when an existing table was created with
        // a different dictionary: the language is a constant inside the column
        // expression, so a config change requires a column swap. Cheap compared
        // to a dimension change: vectors are untouched, no re-embedding.
        await using var tsvCheck = dataSource.CreateCommand(
            """
            SELECT pg_get_expr(d.adbin, d.adrelid)
            FROM pg_attrdef d
            JOIN pg_attribute a ON a.attrelid = d.adrelid AND a.attnum = d.adnum
            WHERE d.adrelid = to_regclass('document_embeddings')
              AND a.attname = 'text_tsv'
            """
        );
        var tsvExpression = await tsvCheck.ExecuteScalarAsync(cancellationToken);
        if (tsvExpression is string expression
            && !expression.Contains($"'{fullTextSettings.Language}'", StringComparison.Ordinal))
        {
            await using var rebuild = dataSource.CreateCommand(
                $$"""
                ALTER TABLE document_embeddings DROP COLUMN text_tsv;
                ALTER TABLE document_embeddings ADD COLUMN text_tsv tsvector
                    GENERATED ALWAYS AS (to_tsvector('{{fullTextSettings.Language}}', text)) STORED;
                CREATE INDEX IF NOT EXISTS idx_embeddings_tsv
                    ON document_embeddings USING gin (text_tsv);
                """
            );
            await rebuild.ExecuteNonQueryAsync(cancellationToken);
        }

        // Legacy rows carry the old metadata key "source"; rename it to
        // "fileName" keeping all other keys. A separate (non-interpolated)
        // command because the JSON path '{fileName}' would clash with the
        // interpolation braces of the DDL batch above. The command also
        // hardens the schema contract for pre-existing tables: fill in NULLs
        // left by older versions, then enforce NOT NULL (safe because the
        // backfills above guarantee every row has doc_id and metadata).
        await using var metadataMigration = dataSource.CreateCommand(
            """
            UPDATE document_embeddings
            SET metadata = jsonb_set(metadata - 'source', '{fileName}', metadata->'source')
            WHERE metadata ? 'source';

            UPDATE document_embeddings
            SET metadata = COALESCE(metadata, '{}'::jsonb)
            WHERE metadata IS NULL;

            ALTER TABLE document_embeddings ALTER COLUMN doc_id SET NOT NULL;
            ALTER TABLE document_embeddings ALTER COLUMN metadata SET NOT NULL;
            ALTER TABLE document_embeddings ALTER COLUMN metadata SET DEFAULT '{}'::jsonb;
            """
        );
        await metadataMigration.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Extracts the dimension from a format_type() output like "vector(1536)".
    /// Returns null when the type has no dimension modifier.
    /// </summary>
    internal static int? ParseVectorDimension(string formattedType)
    {
        var match = Regex.Match(formattedType, @"\((\d+)\)$");
        return match.Success
            ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)
            : null;
    }
}
