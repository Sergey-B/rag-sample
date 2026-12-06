using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace RagSample.Storage;

/// <summary>
/// Language of the PostgreSQL text-search dictionaries used by the keyword
/// branch of hybrid search. Consumed by <see cref="DocumentEmbeddingsSchema"/>
/// (generated column) and <see cref="PgVectorStore"/> (tsquery) — the two MUST
/// stay in sync, which the schema enforces by rebuilding the column on change.
/// </summary>
public sealed class FullTextSettings
{
    /// <summary>PostgreSQL text-search dictionary (english, russian, simple, ...).</summary>
    public string Language { get; init; } = "english";

    public static FullTextSettings FromConfiguration(IConfiguration configuration) => new()
    {
        Language = ValidateLanguage(configuration["Rag:FullTextLanguage"] ?? "english"),
    };

    // Strict validation is mandatory: the language is interpolated into DDL
    // and SQL — a free-form string would be a SQL injection into migrations.
    private static string ValidateLanguage(string language)
        => Regex.IsMatch(language, @"^[a-zA-Z]+$")
            ? language
            : throw new InvalidOperationException(
                $"Rag:FullTextLanguage must be a PostgreSQL dictionary name (letters only), got '{language}'."
            );
}
