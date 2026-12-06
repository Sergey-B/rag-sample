using Microsoft.Extensions.Configuration;

namespace RagSample.Tests.Storage;

public class EmbeddingSettingsTests
{
    private static IConfiguration BuildConfig(params (string Key, string Value)[] pairs)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(
                pairs.Select(p => new KeyValuePair<string, string?>(p.Key, p.Value))
            )
            .Build();

    // A model outside the known-model table: its dimension cannot be inferred
    // here, so any positive value is accepted.
    private const string UnknownModel = "my-custom-embedding";

    [Fact]
    public void FromConfiguration_BindsDimensions()
    {
        var config = BuildConfig(("OpenAI:EmbeddingDimensions", "512"));

        var settings = EmbeddingSettings.FromConfiguration(config, UnknownModel);

        Assert.Equal(512, settings.Dimensions);
    }

    [Fact]
    public void FromConfiguration_DefaultsWhenMissing()
    {
        var settings = EmbeddingSettings.FromConfiguration(BuildConfig(), "text-embedding-3-small");

        Assert.Equal(1536, settings.Dimensions);
    }

    [Fact]
    public void FromConfiguration_NonPositiveDimensions_Throws()
    {
        var config = BuildConfig(("OpenAI:EmbeddingDimensions", "0"));

        Assert.Throws<InvalidOperationException>(
            () => EmbeddingSettings.FromConfiguration(config, "text-embedding-3-small")
        );
    }

    [Fact]
    public void FromConfiguration_DimensionsMismatchKnownModel_Throws()
    {
        // text-embedding-3-large produces 3072-dimensional vectors, not 1536.
        var config = BuildConfig(("OpenAI:EmbeddingDimensions", "1536"));

        var exception = Assert.Throws<InvalidOperationException>(
            () => EmbeddingSettings.FromConfiguration(config, "text-embedding-3-large")
        );
        Assert.Contains("3072", exception.Message);
    }
}
