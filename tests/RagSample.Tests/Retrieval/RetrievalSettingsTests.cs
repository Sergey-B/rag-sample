using Microsoft.Extensions.Configuration;

namespace RagSample.Tests.Retrieval;

public class RetrievalSettingsTests
{
    private static IConfiguration BuildConfig(params (string Key, string Value)[] pairs)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(
                pairs.Select(p => new KeyValuePair<string, string?>(p.Key, p.Value))
            )
            .Build();

    [Fact]
    public void FromConfiguration_BindsAllKeys()
    {
        var config = BuildConfig(
            ("Rag:MinSimilarity", "0.25"),
            ("Rag:CandidatePoolSize", "33"),
            ("Rag:MaxContextChunks", "7")
        );

        var settings = RetrievalSettings.FromConfiguration(config);

        Assert.Equal(0.25, settings.MinSimilarity);
        Assert.Equal(33, settings.CandidatePoolSize);
        Assert.Equal(7, settings.MaxContextChunks);
    }

    [Fact]
    public void FromConfiguration_DefaultsWhenMissing()
    {
        var settings = RetrievalSettings.FromConfiguration(BuildConfig());

        Assert.Equal(0.0, settings.MinSimilarity);
        Assert.Equal(20, settings.CandidatePoolSize);
        Assert.Equal(5, settings.MaxContextChunks);
    }

    [Fact]
    public void FromConfiguration_MinSimilarityOutOfRange_Throws()
    {
        // The threshold speaks in cosine-similarity terms: anything outside
        // [0, 1] is a configuration error, not a valid setting.
        var config = BuildConfig(("Rag:MinSimilarity", "1.5"));

        Assert.Throws<InvalidOperationException>(() => RetrievalSettings.FromConfiguration(config));
    }

    [Fact]
    public void FromConfiguration_NonPositiveCandidatePoolSize_Throws()
    {
        // LIMIT 0 silently breaks retrieval: the pool must be positive.
        var config = BuildConfig(("Rag:CandidatePoolSize", "0"));

        Assert.Throws<InvalidOperationException>(() => RetrievalSettings.FromConfiguration(config));
    }

    [Fact]
    public void FromConfiguration_NonPositiveMaxContextChunks_Throws()
    {
        // Take(0) silently produces an empty context: must be positive.
        var config = BuildConfig(("Rag:MaxContextChunks", "-1"));

        Assert.Throws<InvalidOperationException>(() => RetrievalSettings.FromConfiguration(config));
    }
}
