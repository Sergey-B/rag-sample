using Microsoft.Extensions.Logging.Abstractions;

namespace RagSample.Tests.Core;

public class IndexingEngineTests
{
    private static Document Doc => new("doc-1", "notes.txt", "Alpha one. Beta two. Gamma three.");

    private static IndexingEngine Create(VectorStoreDouble store, EmbeddingGeneratorDouble embedder)
        => new(
            new DocumentChunker(), embedder.Generator, store.Store, NullLogger<IndexingEngine>.Instance
        );

    [Fact]
    public async Task IndexAsync_StoresChunksUnderDocIdWithMetadata()
    {
        // Arrange
        var store = VectorStoreDouble.Create();
        var embedder = EmbeddingGeneratorDouble.Create();
        var engine = Create(store, embedder);

        // Act
        await engine.IndexAsync(Doc, CancellationToken.None);

        // Assert
        Assert.Equal("doc-1", Assert.Single(store.UpsertedDocIds));
        var entries = Assert.Single(store.UpsertedEntries);
        Assert.NotEmpty(entries);
        Assert.All(entries, e => Assert.Equal("notes.txt", e.Metadata["fileName"]));
        // One batched embedding call: exactly one request per chunk.
        Assert.Equal(entries.Count, embedder.Requests.Count);
    }

    [Fact]
    public async Task IndexAsync_EmptyContent_ReplacesWithEmptyEntriesWithoutEmbedding()
    {
        // Arrange
        var store = VectorStoreDouble.Create();
        var embedder = EmbeddingGeneratorDouble.Create();
        var engine = Create(store, embedder);
        var emptyDocument = new Document("doc-1", "notes.txt", "");

        // Act
        await engine.IndexAsync(emptyDocument, CancellationToken.None);

        // Assert: the old version is cleared and the embedding generator is
        // never called (the OpenAI SDK rejects empty input).
        Assert.Equal("doc-1", Assert.Single(store.UpsertedDocIds));
        Assert.Empty(Assert.Single(store.UpsertedEntries));
        Assert.Empty(embedder.Requests);
    }

    [Fact]
    public async Task IndexAsync_WhitespaceOnlyContent_ReplacesWithEmptyEntries()
    {
        // Arrange
        var store = VectorStoreDouble.Create();
        var embedder = EmbeddingGeneratorDouble.Create();
        var engine = Create(store, embedder);

        // Act
        await engine.IndexAsync(new Document("doc-1", "notes.txt", "   "), CancellationToken.None);

        // Assert
        Assert.Empty(Assert.Single(store.UpsertedEntries));
        Assert.Empty(embedder.Requests);
    }

    [Fact]
    public async Task IndexAsync_EmbeddingCountMismatch_ThrowsAndSkipsUpsert()
    {
        // The provider misbehaves and returns fewer vectors than chunks:
        // a silent Zip truncation would re-index the document incomplete.

        // Arrange: a document that produces two chunks, one vector returned.
        var store = VectorStoreDouble.Create();
        var embedder = EmbeddingGeneratorDouble.Create(maxEmbeddings: 1);
        var engine = Create(store, embedder);
        var longDocument = new Document(
            "doc-1", "notes.txt", new string('a', 2000) + ". " + new string('b', 2000) + "."
        );

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => engine.IndexAsync(longDocument, CancellationToken.None)
        );
        // No partial indexing: the store must not be touched at all.
        Assert.Empty(store.UpsertedDocIds);
    }

    [Fact]
    public async Task IndexAsync_NullDocument_ThrowsArgumentNullException()
    {
        // Arrange
        var engine = Create(VectorStoreDouble.Create(), EmbeddingGeneratorDouble.Create());

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => engine.IndexAsync(null!, CancellationToken.None)
        );
    }

    [Fact]
    public async Task IndexAsync_BlankDocId_Throws()
    {
        // Arrange
        var engine = Create(VectorStoreDouble.Create(), EmbeddingGeneratorDouble.Create());

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentException>(
            () => engine.IndexAsync(new Document("  ", "notes.txt", "some text"), CancellationToken.None)
        );
    }

    [Fact]
    public async Task IndexAsync_NullContent_ThrowsArgumentNullException()
    {
        // Arrange
        var engine = Create(VectorStoreDouble.Create(), EmbeddingGeneratorDouble.Create());

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => engine.IndexAsync(new Document("doc-1", "notes.txt", null!), CancellationToken.None)
        );
    }
}
