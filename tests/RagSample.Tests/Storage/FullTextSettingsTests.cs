using Microsoft.Extensions.Configuration;
using RagSample.Storage;

namespace RagSample.Tests.Storage;

public class FullTextSettingsTests
{
    private static IConfiguration BuildConfig(params (string Key, string Value)[] pairs)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(
                pairs.Select(p => new KeyValuePair<string, string?>(p.Key, p.Value))
            )
            .Build();

    [Fact]
    public void FromConfiguration_BindsLanguage()
    {
        var config = BuildConfig(("Rag:FullTextLanguage", "russian"));

        Assert.Equal("russian", FullTextSettings.FromConfiguration(config).Language);
    }

    [Fact]
    public void FromConfiguration_DefaultsToEnglish()
    {
        Assert.Equal("english", FullTextSettings.FromConfiguration(BuildConfig()).Language);
    }

    [Fact]
    public void FromConfiguration_EmptyLanguage_Throws()
    {
        var config = BuildConfig(("Rag:FullTextLanguage", ""));

        Assert.Throws<InvalidOperationException>(() => FullTextSettings.FromConfiguration(config));
    }

    [Fact]
    public void FromConfiguration_InjectionPayload_Throws()
    {
        // The language is interpolated into DDL and SQL — a free-form string
        // would be a SQL injection into the migration.
        var config = BuildConfig(("Rag:FullTextLanguage", "english'); DROP TABLE document_embeddings; --"));

        Assert.Throws<InvalidOperationException>(() => FullTextSettings.FromConfiguration(config));
    }
}
