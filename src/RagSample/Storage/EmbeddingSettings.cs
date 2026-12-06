using Microsoft.Extensions.Configuration;

namespace RagSample.Storage;

/// <summary>
/// Embedding infrastructure settings consumed by <see cref="DocumentEmbeddingsSchema"/>.
/// </summary>
public sealed class EmbeddingSettings
{
    /// <summary>Dimension of the embedding model (text-embedding-3-small = 1536).</summary>
    public int Dimensions { get; init; } = 1536;

    // Well-known OpenAI embedding models and their fixed output size. Used only
    // to catch a model/dimensions mismatch at startup; unknown models (custom
    // deployments, gateways) skip the check — their size cannot be inferred here.
    private static readonly Dictionary<string, int> KnownModelDimensions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["text-embedding-3-small"] = 1536,
            ["text-embedding-3-large"] = 3072,
            ["text-embedding-ada-002"] = 1536,
        };

    public static EmbeddingSettings FromConfiguration(
        IConfiguration configuration, string embeddingModel
    )
    {
        var dimensions = ValidateDimensions(
            configuration.GetValue<int?>("OpenAI:EmbeddingDimensions") ?? 1536
        );
        ValidateAgainstModel(embeddingModel, dimensions);
        return new() { Dimensions = dimensions };
    }

    private static int ValidateDimensions(int dimensions)
        => dimensions > 0
            ? dimensions
            : throw new InvalidOperationException(
                $"OpenAI:EmbeddingDimensions must be positive, got {dimensions}."
            );

    private static void ValidateAgainstModel(string embeddingModel, int dimensions)
    {
        if (KnownModelDimensions.TryGetValue(embeddingModel, out var expected) && expected != dimensions)
        {
            throw new InvalidOperationException(
                $"OpenAI:EmbeddingDimensions is {dimensions}, but '{embeddingModel}' produces {expected}-dimensional vectors. " +
                "Align them, or the pgvector column size will not match the model."
            );
        }
    }
}
