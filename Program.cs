using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OpenAI;

var builder = WebApplication.CreateBuilder(args);

// AI services
var apiKey = builder.Configuration["OpenAI:ApiKey"]
    ?? throw new InvalidOperationException("OpenAI:ApiKey is not configured (appsettings.json or environment variables)");

var openAiClient = new OpenAIClient(apiKey);

builder.Services.AddChatClient(openAiClient.GetChatClient("gpt-4o").AsIChatClient());

builder.Services.AddEmbeddingGenerator(
    openAiClient.GetEmbeddingClient("text-embedding-3-small").AsIEmbeddingGenerator()
);

// Npgsql data source with pgvector support.
// UseVector() (from the Pgvector.Npgsql namespace) teaches Npgsql
// to map Vector parameters. Without it, every Vector parameter throws.
var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("Connection string 'Postgres' is not configured");

var dataSourceBuilder = new NpgsqlDataSourceBuilder(connectionString);
dataSourceBuilder.UseVector();
var dataSource = dataSourceBuilder.Build();
var embeddingDimensions = builder.Configuration.GetValue<int?>("OpenAI:EmbeddingDimensions") ?? 1536;

// Vector store
builder.Services.AddSingleton(dataSource);
builder.Services.AddSingleton(new PgVectorStore(dataSource, embeddingDimensions));
builder.Services.AddSingleton<IVectorStore>(sp => sp.GetRequiredService<PgVectorStore>());
builder.Services.AddSingleton<DocumentChunker>();
builder.Services.AddScoped<ReRanker>();
builder.Services.AddScoped<RagPipeline>();

var app = builder.Build();

// Create the vector extension, table, and index before serving traffic
await app.Services.GetRequiredService<PgVectorStore>().InitializeAsync(CancellationToken.None);

// Index a document
app.MapPost(
    "/api/documents",
    async (RagPipeline rag, DocumentUploadRequest request, CancellationToken ct) =>
    {
        var docId = string.IsNullOrWhiteSpace(request.DocId) ? request.FileName : request.DocId;
        await rag.IndexDocumentAsync(new Document(docId, request.FileName, request.Content), ct);

        return Results.Ok("Document indexed successfully");
    }
);

// Query the knowledge base
app.MapPost(
    "/api/query",
    async (RagPipeline rag, QueryRequest request, IConfiguration config, CancellationToken ct) =>
    {
        var minSimilarity = config.GetValue<double?>("Rag:MinSimilarity") ?? 0.0;
        var answer = await rag.QueryAsync(request.Question, minSimilarity, ct);
        return Results.Ok(answer);
    }
);

app.Run();

public record DocumentUploadRequest(string FileName, string Content, string? DocId = null);

public record QueryRequest(string Question);
