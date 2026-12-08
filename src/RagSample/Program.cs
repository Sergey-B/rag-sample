using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using RagSample.Api;
using RagSample.Retrieval;
using RagSample.Storage;

var builder = WebApplication.CreateBuilder(args);

// Model names are optional knobs: absent or blank values fall back to the
// documented defaults, so the sample runs with just an API key and a
// connection string, and appsettings.json overrides them.
var chatModel = ConfiguredOrDefault(builder.Configuration["OpenAI:ChatModel"], "gpt-4o");
var embeddingModel = ConfiguredOrDefault(
    builder.Configuration["OpenAI:EmbeddingModel"], "text-embedding-3-small"
);

var apiKey = RequireConfigured(builder.Configuration["OpenAI:ApiKey"], "OpenAI:ApiKey");

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("Connection string 'Postgres' is not configured");

// The pgvector extension must exist BEFORE the data source is built: Npgsql
// caches the database type inventory on the data source's first connection,
// and the batched upsert's Vector[] parameters resolve the '_vector' datatype
// from that cache — a cache captured before the extension exists is missing it
// for the whole process. Same bootstrap pattern as the test fixture.
await using (var bootstrap = new NpgsqlConnection(connectionString))
{
    await bootstrap.OpenAsync();
    await new NpgsqlCommand("CREATE EXTENSION IF NOT EXISTS vector", bootstrap)
        .ExecuteNonQueryAsync();
}

// Optional proxy for OpenAI traffic (http/https/socks5, e.g. socks5://127.0.0.1:10808):
// direct access can be region-blocked (HTTP 403 unsupported_country_region_territory),
// and the SDK's default transport ignores socks5:// in HTTP(S)_PROXY variables.
var openAiProxy = ResolveProxy(builder.Configuration["OpenAI:Proxy"]);

// Fail-fast configuration: every knob is bound and validated here, so an
// invalid value aborts the startup instead of failing each request.
var retrievalSettings = RetrievalSettings.FromConfiguration(builder.Configuration);
// The dimension must match the embedding model: a mismatch only surfaces as a
// pgvector insert error, long after indexing reported success.
var embeddingSettings = EmbeddingSettings.FromConfiguration(builder.Configuration, embeddingModel);
var fullTextSettings = FullTextSettings.FromConfiguration(builder.Configuration);

builder.Services.AddRagServices(
    connectionString, retrievalSettings, embeddingSettings, fullTextSettings, apiKey,
    chatModel, embeddingModel, openAiProxy
);

builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<RagExceptionHandler>();

var app = builder.Build();

app.UseExceptionHandler();

// Create the vector extension, table, and indexes before serving traffic
await app.Services.GetRequiredService<DocumentEmbeddingsSchema>().InitializeAsync(CancellationToken.None);

app.MapRagEndpoints();

// MCP endpoint (Streamable HTTP) for LLM hosts: the tools live in Api.RagMcpTools.
app.MapMcp("/mcp");

app.Run();

// Exposes the entry point to WebApplicationFactory (MCP endpoint integration tests).

// A missing or blank value aborts startup, naming the exact configuration key.
static string RequireConfigured(string? value, string key)
    => string.IsNullOrWhiteSpace(value)
        ? throw new InvalidOperationException($"{key} is not configured (appsettings.json or environment variables)")
        : value.Trim();

// Model names deliberately do NOT fail fast (unlike ApiKey / connection string):
// missing AND blank both mean "use the documented default", so a half-filled
// appsettings.json cannot pass "" into the OpenAI SDK — that would surface as
// an obscure per-request failure instead of running against the default model.
static string ConfiguredOrDefault(string? value, string defaultValue)
    => string.IsNullOrWhiteSpace(value) ? defaultValue : value.Trim();

// The OpenAI proxy is optional: absent/blank means direct connection. When
// present it must be an absolute URI with a scheme the .NET proxy stack
// supports (socks5 requires the SocketsHttpHandler proxy, hence the explicit
// allow-list instead of accepting any URI the parser would take).
static string? ResolveProxy(string? value)
{
    if (string.IsNullOrWhiteSpace(value))
    {
        return null;
    }

    if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
        || uri.Scheme is not ("http" or "https" or "socks5"))
    {
        throw new InvalidOperationException(
            $"OpenAI:Proxy must be an absolute proxy URI with scheme http, https or socks5, got '{value}'."
        );
    }

    return uri.ToString();
}

// Exposes the entry point to WebApplicationFactory (MCP endpoint integration tests).
public partial class Program
{
}
