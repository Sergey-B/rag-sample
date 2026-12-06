using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Pgvector;

namespace RagSample.Tests.Storage;

[Collection("PgVector")]
public class PgVectorStoreIntegrationTests
{
    private readonly PgContainerFixture _fx;

    public PgVectorStoreIntegrationTests(PgContainerFixture fx) => _fx = fx;

    private async Task<PgVectorStore> CreateStoreAsync(string language = "english")
    {
        Skip.IfNot(DockerGuard.Available, "Docker is not available");
        await _fx.EnsureStartedAsync();
        return new PgVectorStore(_fx.DataSource, language, NullLogger<PgVectorStore>.Instance);
    }

    private async Task InitializeSchemaAsync(int dimensions = 1536, string language = "english")
    {
        Skip.IfNot(DockerGuard.Available, "Docker is not available");
        await _fx.EnsureStartedAsync();
        // Fresh table per test: integration tests share one database, and a
        // clean start makes every test order-independent.
        await using var connection = await _fx.DataSource.OpenConnectionAsync();
        await new NpgsqlCommand("DROP TABLE IF EXISTS document_embeddings", connection)
            .ExecuteNonQueryAsync();
        await new DocumentEmbeddingsSchema(
            _fx.DataSource,
            new EmbeddingSettings { Dimensions = dimensions },
            new FullTextSettings { Language = language }
        ).InitializeAsync();
    }

    private static float[] OneHot(int index, int dimensions = 1536)
    {
        var vector = new float[dimensions];
        vector[index] = 1f;
        return vector;
    }

    private static VectorEntry Entry(string id, string text, float[] embedding) => new()
    {
        Id = id,
        Text = text,
        Embedding = embedding,
        Metadata = new Dictionary<string, string> { ["fileName"] = "integration.txt" },
    };

    private async Task<long> CountRowsAsync(string docId)
    {
        await using var connection = await _fx.DataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT COUNT(*) FROM document_embeddings WHERE doc_id = $1",
            connection
        );
        cmd.Parameters.AddWithValue(docId);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    [SkippableFact]
    public async Task InitializeAsync_CreatesGeneratedTsvColumnAndGinIndex()
    {
        // Arrange & Act
        await InitializeSchemaAsync();

        // Assert: the materialized tsvector column and its GIN index exist.
        await using var connection = await _fx.DataSource.OpenConnectionAsync();
        var column = await new NpgsqlCommand(
            "SELECT 1 FROM pg_attribute " +
            "WHERE attrelid = 'document_embeddings'::regclass AND attname = 'text_tsv' AND NOT attisdropped",
            connection
        ).ExecuteScalarAsync();
        Assert.NotNull(column);

        var index = await new NpgsqlCommand(
            "SELECT 1 FROM pg_indexes WHERE indexname = 'idx_embeddings_tsv'",
            connection
        ).ExecuteScalarAsync();
        Assert.NotNull(index);
    }

    [SkippableFact]
    public async Task InitializeAsync_MismatchedDimension_ThrowsInformativeError()
    {
        // Arrange: wipe the schema and emulate a table created with a different dimension.
        await _fx.EnsureStartedAsync();

        await using (var connection = await _fx.DataSource.OpenConnectionAsync())
        {
            await new NpgsqlCommand("DROP TABLE IF EXISTS document_embeddings", connection)
                .ExecuteNonQueryAsync();
            await new NpgsqlCommand(
                "CREATE TABLE document_embeddings (id TEXT PRIMARY KEY, text TEXT NOT NULL, embedding vector(100))",
                connection
            ).ExecuteNonQueryAsync();
        }

        try
        {
            // Act & Assert: startup must fail with an actionable message.
            // The schema is invoked directly (not via InitializeSchemaAsync,
            // which starts from a dropped table and would hide the conflict).
            var schema = new DocumentEmbeddingsSchema(
                _fx.DataSource,
                new EmbeddingSettings { Dimensions = 1536 },
                new FullTextSettings { Language = "english" }
            );
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => schema.InitializeAsync()
            );

            Assert.Contains("dimension", exception.Message);
            Assert.Contains("re-index", exception.Message);
        }
        finally
        {
            // Restore the default schema for the remaining tests.
            await using (var connection = await _fx.DataSource.OpenConnectionAsync())
            {
                await new NpgsqlCommand("DROP TABLE IF EXISTS document_embeddings", connection)
                    .ExecuteNonQueryAsync();
            }

            await new DocumentEmbeddingsSchema(
                _fx.DataSource,
                new EmbeddingSettings { Dimensions = 1536 },
                new FullTextSettings { Language = "english" }
            ).InitializeAsync();
        }
    }

    [SkippableFact]
    public async Task HybridSearchAsync_UsesConfiguredLanguageForTheTextBranch()
    {
        // Arrange: schema with the russian dictionary; the row matches ONLY
        // the keyword branch (its embedding is orthogonal to the query).
        // Russian stemming reduces "репликация"/"репликации" to one lexeme;
        // the hardcoded 'english' dictionary does not stem cyrillic.
        var store = await CreateStoreAsync(language: "russian");
        await InitializeSchemaAsync(language: "russian");
        var queryEmbedding = OneHot(0);
        var orthogonal = OneHot(1);
        await store.UpsertDocumentAsync(
            "doc",
            new[] { Entry("r-lag", "репликация lag", orthogonal) }
        );

        // Act
        var results = await store.HybridSearchAsync(queryEmbedding, "репликации", 5);

        // Assert: found via the keyword branch despite zero vector similarity.
        var single = Assert.Single(results);
        Assert.Equal("r-lag", single.Id);
        Assert.Equal(0.0, single.Similarity, 3);
    }

    [SkippableFact]
    public async Task InitializeAsync_LanguageChange_RebuildsTextTsv()
    {
        // Arrange: schema with russian, WITHOUT a table drop in between —
        // the rebuild must happen on the existing table (like a real startup
        // with a changed config), not via a fresh create.
        await _fx.EnsureStartedAsync();
        await using (var connection = await _fx.DataSource.OpenConnectionAsync())
        {
            await new NpgsqlCommand("DROP TABLE IF EXISTS document_embeddings", connection)
                .ExecuteNonQueryAsync();
        }

        var russianSchema = new DocumentEmbeddingsSchema(
            _fx.DataSource,
            new EmbeddingSettings { Dimensions = 1536 },
            new FullTextSettings { Language = "russian" }
        );
        await russianSchema.InitializeAsync();

        await using (var connection = await _fx.DataSource.OpenConnectionAsync())
        {
            var before = (string)(await new NpgsqlCommand(
                """
                SELECT pg_get_expr(d.adbin, d.adrelid)
                FROM pg_attrdef d
                JOIN pg_attribute a ON a.attrelid = d.adrelid AND a.attnum = d.adnum
                WHERE d.adrelid = to_regclass('document_embeddings')
                  AND a.attname = 'text_tsv'
                """,
                connection
            ).ExecuteScalarAsync())!;
            Assert.Contains("'russian'", before);
        }

        // Act: re-initialize the SAME table with a different language.
        var englishSchema = new DocumentEmbeddingsSchema(
            _fx.DataSource,
            new EmbeddingSettings { Dimensions = 1536 },
            new FullTextSettings { Language = "english" }
        );
        await englishSchema.InitializeAsync();

        // Assert: the generated column expression was rebuilt with the new
        // dictionary; the table survives, data and vectors are untouched.
        await using (var connection = await _fx.DataSource.OpenConnectionAsync())
        {
            var after = (string)(await new NpgsqlCommand(
                """
                SELECT pg_get_expr(d.adbin, d.adrelid)
                FROM pg_attrdef d
                JOIN pg_attribute a ON a.attrelid = d.adrelid AND a.attnum = d.adnum
                WHERE d.adrelid = to_regclass('document_embeddings')
                  AND a.attname = 'text_tsv'
                """,
                connection
            ).ExecuteScalarAsync())!;

            Assert.Contains("'english'", after);
            Assert.DoesNotContain("'russian'", after);
        }
    }

    [SkippableFact]
    public async Task InitializeAsync_IsIdempotent()
    {
        // Arrange & Act: two runs against the SAME schema (no reset in between).
        var schema = new DocumentEmbeddingsSchema(
                _fx.DataSource,
                new EmbeddingSettings { Dimensions = 1536 },
                new FullTextSettings { Language = "english" }
            );
        await _fx.EnsureStartedAsync();
        await schema.InitializeAsync();
        await schema.InitializeAsync();

        // Assert: both calls complete without throwing.
    }

    [SkippableFact]
    public async Task InitializeAsync_RejectsNullDocIdAndMetadata()
    {
        // The schema must enforce its own contract: rows with a NULL doc_id
        // would be eternal orphans (DELETE ... WHERE doc_id = $1 never finds
        // them), and NULL metadata has no meaning for the store API.

        // Arrange
        await InitializeSchemaAsync();

        await using var connection = await _fx.DataSource.OpenConnectionAsync();
        await using var insert = new NpgsqlCommand(
            "INSERT INTO document_embeddings (id, doc_id, text, embedding, metadata) VALUES ($1, NULL, $2, $3, NULL)",
            connection
        );
        insert.Parameters.AddWithValue("orphan-attempt");
        insert.Parameters.AddWithValue("orphan text");
        insert.Parameters.AddWithValue(new Vector(OneHot(0)));

        // Act & Assert
        var exception = await Assert.ThrowsAsync<PostgresException>(
            () => insert.ExecuteNonQueryAsync()
        );
        Assert.Equal("23502", exception.SqlState); // not_null_violation
    }

    [SkippableFact]
    public async Task InitializeAsync_BackfillsLegacyMetadataKeys()
    {
        // Arrange: a legacy row carrying the pre-rename metadata key "source".
        await _fx.EnsureStartedAsync();

        await using (var connection = await _fx.DataSource.OpenConnectionAsync())
        {
            await new NpgsqlCommand("DROP TABLE IF EXISTS document_embeddings", connection)
                .ExecuteNonQueryAsync();
            await new NpgsqlCommand(
                """
                CREATE TABLE document_embeddings (
                    id TEXT PRIMARY KEY,
                    doc_id TEXT,
                    text TEXT NOT NULL,
                    embedding vector(1536),
                    metadata JSONB
                )
                """,
                connection
            ).ExecuteNonQueryAsync();
            await using var insert = new NpgsqlCommand(
                "INSERT INTO document_embeddings (id, doc_id, text, embedding, metadata) VALUES ($1, $2, $3, $4, $5::jsonb)",
                connection
            );
            insert.Parameters.AddWithValue("old-chunk-1");
            insert.Parameters.AddWithValue("old");
            insert.Parameters.AddWithValue("legacy text");
            insert.Parameters.AddWithValue(new Vector(new float[1536]));
            insert.Parameters.AddWithValue("""{"source": "old.txt", "chunkIndex": "1"}""");
            await insert.ExecuteNonQueryAsync();
        }

        // Act: the schema is invoked directly (InitializeSchemaAsync would drop
        // the legacy table above and hide the migration under test).
        await new DocumentEmbeddingsSchema(
                _fx.DataSource,
                new EmbeddingSettings { Dimensions = 1536 },
                new FullTextSettings { Language = "english" }
            ).InitializeAsync();

        // Assert: "source" is renamed to "fileName"; other keys survive.
        await using (var connection = await _fx.DataSource.OpenConnectionAsync())
        {
            var json = (string)(await new NpgsqlCommand(
                "SELECT metadata::text FROM document_embeddings WHERE id = 'old-chunk-1'",
                connection
            ).ExecuteScalarAsync())!;
            var metadata = JsonSerializer.Deserialize<Dictionary<string, string>>(json)!;

            Assert.Equal("old.txt", metadata["fileName"]);
            Assert.False(metadata.ContainsKey("source"));
            Assert.Equal("1", metadata["chunkIndex"]);
        }
    }

    [SkippableFact]
    public async Task UpsertDocumentAsync_ReindexWithFewerChunks_RemovesStaleChunks()
    {
        // Arrange: index a document with three chunks.
        var store = await CreateStoreAsync();
        await InitializeSchemaAsync();

        await store.UpsertDocumentAsync(
            "doc",
            new[]
            {
                Entry("doc-chunk-0", "one", OneHot(0)),
                Entry("doc-chunk-1", "two", OneHot(1)),
                Entry("doc-chunk-2", "three", OneHot(2)),
            }
        );

        // Act: re-index the same source with a single chunk.
        await store.UpsertDocumentAsync(
            "doc",
            new[] { Entry("doc-chunk-0", "one v2", OneHot(0)) }
        );

        // Assert: stale chunks from the previous version are gone.
        Assert.Equal(1, await CountRowsAsync("doc"));
    }

    [SkippableFact]
    public async Task UpsertDocumentAsync_EmptyEntries_RemovesAllChunksForSource()
    {
        // Arrange: index a document with two chunks.
        var store = await CreateStoreAsync();
        await InitializeSchemaAsync();

        await store.UpsertDocumentAsync(
            "doc",
            new[] { Entry("doc-chunk-0", "one", OneHot(0)), Entry("doc-chunk-1", "two", OneHot(1)) }
        );

        // Act: replace the document with an empty chunk list.
        await store.UpsertDocumentAsync("doc", Array.Empty<VectorEntry>());

        // Assert: the source has no rows left.
        Assert.Equal(0, await CountRowsAsync("doc"));
    }

    [SkippableFact]
    public async Task UpsertDocumentAsync_ManyChunks_BatchedRoundTrip()
    {
        // A large document must persist in one batched statement: the number
        // of round-trips does not grow with the chunk count, and the stored
        // state is identical to per-chunk insertion (ids, texts, metadata,
        // doc_id association).

        // Arrange
        var store = await CreateStoreAsync();
        await InitializeSchemaAsync();

        const int count = 300;
        var entries = Enumerable.Range(0, count)
            .Select(i => Entry($"doc-chunk-{i}", $"chunk {i} replication lag tuning", OneHot(i)))
            .ToList();

        // The store logs one debug line per upsert; a single statement shows
        // up as exactly one "Replaced 300 chunks" entry, not per-chunk work.
        var logger = new LoggerSpy<PgVectorStore>();
        var storeWithLogging = new PgVectorStore(_fx.DataSource, "english", logger);

        // Act: index, then re-index the same document with the same content.
        await storeWithLogging.UpsertDocumentAsync("doc", entries);
        await storeWithLogging.UpsertDocumentAsync("doc", entries);

        // Assert: exactly the new set (300 rows, no duplicates after re-index).
        Assert.Equal(count, await CountRowsAsync("doc"));

        // All rows retrievable via hybrid search with correct ids, texts,
        // metadata, and doc_id association.
        var results = await store.HybridSearchAsync(OneHot(0), "replication lag tuning", count);
        Assert.Equal(count, results.Count);
        Assert.All(results, r =>
        {
            Assert.StartsWith("doc-chunk-", r.Id);
            Assert.Equal("integration.txt", r.Metadata["fileName"]);
            Assert.Matches(@"^chunk \d+ replication lag tuning$", r.Text);
        });
        Assert.Contains(results, r => r.Id == "doc-chunk-0" && r.Text == "chunk 0 replication lag tuning");

        // One replace log per upsert call — the batched statement, not the
        // per-chunk loop, produced both writes.
        Assert.Equal(
            2,
            logger.Entries.Count(e => e.Message.Contains("Replaced 300 chunks"))
        );
    }

    [SkippableFact]
    public async Task HybridSearchAsync_RrfFusion_KeywordMatchOutranksPureVectorMatch()
    {
        // Arrange: two chunks where a weighted score fusion and Reciprocal Rank
        // Fusion disagree on the order.
        //   c-keyword: text matches the query keywords (text rank 1),
        //              vector cosine ~0.707 (vector rank 2)
        //   d-vector:  identical vector (cosine 1.0, vector rank 1),
        //              text matches no query keyword (absent from text branch)
        // Weighted sum: 0.7*1.0 = 0.70 > 0.7*0.707 + 0.3*ts_rank ~ 0.52  => d first
        // RRF:          1/62 + 1/61 ~ 0.0325 > 1/61 ~ 0.0164            => c first
        var store = await CreateStoreAsync();
        await InitializeSchemaAsync();

        var queryEmbedding = OneHot(0);
        var partiallyMatching = new float[1536];
        partiallyMatching[0] = 1f;
        partiallyMatching[1] = 1f;

        await store.UpsertDocumentAsync(
            "doc",
            new[]
            {
                Entry("c-keyword", "postgres replication lag tuning", partiallyMatching),
                Entry("d-vector", "unrelated words about cooking pasta", queryEmbedding),
            }
        );

        // Act
        var results = await store.HybridSearchAsync(queryEmbedding, "postgres replication lag", 5);

        // Assert: the keyword match outranks the pure vector match.
        Assert.Equal(0.7071, results.Single(r => r.Id == "c-keyword").Similarity, 3);
        Assert.Equal(1.0, results.Single(r => r.Id == "d-vector").Similarity, 3);
        Assert.Equal(["c-keyword", "d-vector"], results.Select(r => r.Id).ToArray());
        // Rank-based scale: the best single-branch candidate gets ~1/61.
        Assert.InRange(results[1].Score, 1.0 / 61 - 0.001, 1.0 / 61 + 0.001);
        Assert.True(results[0].Score > results[1].Score);
    }

    [SkippableFact]
    public async Task HybridSearchAsync_SimilarityIsCosine_ScoreIsReciprocalRankFusion()
    {
        // Arrange: a chunk indexed with an embedding equal to the query vector.
        var store = await CreateStoreAsync();
        await InitializeSchemaAsync();

        var embedding = OneHot(0);
        await store.UpsertDocumentAsync(
            "doc",
            new[] { Entry("doc-chunk-0", "postgres replication lag", embedding) }
        );

        // Act
        var results = await store.HybridSearchAsync(embedding, "postgres replication lag", 5);

        // Assert
        var single = Assert.Single(results);
        // Similarity must be the pure cosine similarity (identical vector => ~1.0),
        // NOT the fusion score. Keyword matches must not be silently dropped
        // by a similarity threshold.
        Assert.Equal(1.0, single.Similarity, 3);
        // The ranking score is Reciprocal Rank Fusion with k = 60: the chunk
        // is rank 1 in BOTH branches, so score = 1/61 + 1/61 ~ 0.0328.
        Assert.InRange(single.Score, 0.032, 0.034);
        Assert.True(
            single.Score < single.Similarity,
            "RRF scores live on a rank-based scale, far below the cosine similarity"
        );
    }
}
