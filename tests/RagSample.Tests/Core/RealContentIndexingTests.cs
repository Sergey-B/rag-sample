using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using RagSample.Core;
using RagSample.Domain;
using RagSample.Storage;

namespace RagSample.Tests.Core;

/// <summary>
/// Real-content end-to-end test over the storage layer: indexes the full
/// Russian-language primer on functional domain modeling (original text,
/// tests/TestData) through the real chunker and the batched upsert, then
/// retrieves it via the full-text hybrid branch with Russian architecture
/// queries. The schema uses the 'russian' dictionary so Cyrillic lexemes
/// stem; embeddings are the fake generator, so assertions rely on the
/// keyword branch and stored state.
/// </summary>
[Collection("PgVector")]
public class RealContentIndexingTests
{
    private readonly PgContainerFixture _fx;

    public RealContentIndexingTests(PgContainerFixture fx) => _fx = fx;

    private static string PrimerText() => File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "TestData", "functional-domain-modeling-ru.txt")
    );

    private async Task<PgVectorStore> CreateFreshStoreAsync()
    {
        Skip.IfNot(DockerGuard.Available, "Docker is not available");
        await _fx.EnsureStartedAsync();

        await using var connection = await _fx.DataSource.OpenConnectionAsync();
        await new NpgsqlCommand(
            "DROP TABLE IF EXISTS document_embeddings", connection
        ).ExecuteNonQueryAsync();
        await new DocumentEmbeddingsSchema(
            _fx.DataSource,
            new EmbeddingSettings { Dimensions = 2 },
            new FullTextSettings { Language = "russian" }
        ).InitializeAsync();

        return new PgVectorStore(_fx.DataSource, "russian", NullLogger<PgVectorStore>.Instance);
    }

    private async Task<long> CountRowsAsync(string docId)
    {
        await using var connection = await _fx.DataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT COUNT(*) FROM document_embeddings WHERE doc_id = $1", connection
        );
        cmd.Parameters.AddWithValue(docId);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    [SkippableFact]
    public async Task FunctionalDdmPrimer_ChunksIndexesAndRetrievesRussianQueries()
    {
        // Arrange: the primer flows through the real chunker.
        var store = await CreateFreshStoreAsync();
        var embedder = EmbeddingGeneratorDouble.Create();
        var indexing = new IndexingEngine(
            new DocumentChunker(), embedder.Generator, store, NullLogger<IndexingEngine>.Instance
        );
        var document = new Document(
            "functional-ddm", "functional-domain-modeling-ru.txt", PrimerText()
        );

        // Act: index, then re-index the same content.
        await indexing.IndexAsync(document, CancellationToken.None);
        var rowsAfterFirst = await CountRowsAsync("functional-ddm");
        await indexing.IndexAsync(document, CancellationToken.None);

        // Assert: a text of this length must span several chunks, and the
        // re-index must leave exactly one full version.
        Assert.InRange(rowsAfterFirst, 2, 8);
        Assert.Equal(rowsAfterFirst, await CountRowsAsync("functional-ddm"));

        // Russian architecture queries over the full-text branch: the 'russian'
        // dictionary stems both the query and the indexed text.
        var results = await store.HybridSearchAsync(
            new[] { 1f, 0f }, "недопустимые состояния непредставимыми", 10
        );
        Assert.NotEmpty(results);
        Assert.All(results, r =>
            Assert.Equal("functional-domain-modeling-ru.txt", r.Metadata["fileName"])
        );
        Assert.Contains(results, r => r.Text.Contains("состояни"));

        var simpleTypes = await store.HybridSearchAsync(
            new[] { 1f, 0f }, "простые типы вместо примитивов", 10
        );
        Assert.Contains(simpleTypes, r => r.Text.Contains("примитив"));

        var boundaries = await store.HybridSearchAsync(
            new[] { 1f, 0f }, "границы агрегатов транзакции", 10
        );
        Assert.Contains(boundaries, r => r.Text.Contains("агрегат"));

        // The full-text branch finds nothing for terms absent from the primer
        // (the vector branch still returns candidates — fake embeddings are
        // direction-similar — but no keyword-only match appears).
        var miss = await store.HybridSearchAsync(new[] { 1f, 0f }, "паровоз чугунок", 10);
        Assert.DoesNotContain(miss, r => !r.MatchedByVector);
        Assert.DoesNotContain(miss, r => r.Text.Contains("паровоз") || r.Text.Contains("чугунок"));
    }
}
