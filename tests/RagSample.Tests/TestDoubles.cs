using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using NSubstitute;
using System.Text.Json;

namespace RagSample.Tests;

/// <summary>
/// Thin wrappers around NSubstitute substitutes that expose captured arguments
/// as plain lists, keeping assertions in tests readable.
/// </summary>

/// <summary>Collects log entries so tests can assert on observability.</summary>
internal sealed class LoggerSpy<T> : ILogger<T> where T : notnull
{
    public List<(LogLevel Level, string Message)> Entries { get; } = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter
    ) => Entries.Add((logLevel, formatter(state, exception)));
}

internal sealed class VectorStoreDouble
{
    public IVectorStore Store { get; } = Substitute.For<IVectorStore>();

    public List<string> UpsertedDocIds { get; } = new();
    public List<IReadOnlyList<VectorEntry>> UpsertedEntries { get; } = new();
    public List<int> HybridTopKs { get; } = new();

    private VectorStoreDouble()
    {
        // Capture hybrid-search topK arguments for assertions.
        Store.HybridSearchAsync(
            Arg.Any<float[]>(),
            Arg.Any<string>(),
            Arg.Do<int>(topK => HybridTopKs.Add(topK)),
            Arg.Any<CancellationToken>());

        Store.UpsertDocumentAsync(
                Arg.Do<string>(id => UpsertedDocIds.Add(id)),
                Arg.Do<IReadOnlyList<VectorEntry>>(entries => UpsertedEntries.Add(entries)),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.CompletedTask);
    }

    public static VectorStoreDouble Create() => new();

    public void ReturnFromHybridSearch(params VectorSearchResult[] results)
        => Store.HybridSearchAsync(
                Arg.Any<float[]>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(results.ToList()));
}

internal sealed class EmbeddingGeneratorDouble
{
    public IEmbeddingGenerator<string, Embedding<float>> Generator { get; } =
        Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>();

    /// <summary>Inputs received, in order (one entry per generated embedding).</summary>
    public List<string> Requests { get; } = new();

    private readonly int? _maxEmbeddings;

    private EmbeddingGeneratorDouble(int? maxEmbeddings)
    {
        _maxEmbeddings = maxEmbeddings;

        Generator.GenerateAsync(
                Arg.Do<IEnumerable<string>>(inputs => Requests.AddRange(inputs)),
                Arg.Any<EmbeddingGenerationOptions?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(callInfo =>
            {
                var result = new GeneratedEmbeddings<Embedding<float>>();
                var index = 0;
                foreach (var _ in callInfo.Arg<IEnumerable<string>>())
                {
                    index++;
                    // Position-dependent vector so a chunks/embeddings desync is detectable.
                    if (_maxEmbeddings is null || result.Count < _maxEmbeddings)
                    {
                        result.Add(new Embedding<float>(new[] { 0.25f + index * 0.1f, 0.5f }));
                    }
                }

                return Task.FromResult(result);
            });
    }

    /// <param name="maxEmbeddings">
    /// Simulates a misbehaving provider: when set, fewer vectors are returned
    /// than inputs received.
    /// </param>
    public static EmbeddingGeneratorDouble Create(int? maxEmbeddings = null) => new(maxEmbeddings);
}

internal sealed class ChatClientDouble
{
    public IChatClient Client { get; } = Substitute.For<IChatClient>();

    public List<List<ChatMessage>> Requests { get; } = new();

    // Read at call time by the ctor-registered Returns spec, so tests can
    // simply assign a new value.
    public string ResponseText { get; set; } = "fake answer";

    private ChatClientDouble()
    {
        Client.GetResponseAsync(
                Arg.Do<IEnumerable<ChatMessage>>(messages => Requests.Add(messages.ToList())),
                Arg.Any<ChatOptions?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns<ChatResponse>(callInfo => new ChatResponse(new ChatMessage(ChatRole.Assistant, ResponseText)));
    }

    public static ChatClientDouble Create() => new();

    /// <summary>Simulates the model replying with text that cannot be parsed as JSON.</summary>
    public void FailParsing()
        => Client.GetResponseAsync(
                Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>()
            )
            .Returns<ChatResponse>(callInfo => throw new JsonException("model replied with unparseable text"));
}
