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
builder.Services.AddSingleton(dataSourceBuilder.Build());

// Vector store
builder.Services.AddSingleton<PgVectorStore>();
builder.Services.AddSingleton<IVectorStore>(sp => sp.GetRequiredService<PgVectorStore>());
builder.Services.AddSingleton<DocumentChunker>();
builder.Services.AddScoped<RagPipeline>();

var app = builder.Build();

// Create the vector extension, table, and index before serving traffic
await app.Services.GetRequiredService<PgVectorStore>().InitializeAsync(CancellationToken.None);

// Index a document
app.MapPost(
    "/api/documents",
    async (RagPipeline rag, DocumentUploadRequest request, CancellationToken ct) =>
    {
        await rag.IndexDocumentAsync(new Document(request.FileName, request.Content), ct);

        return Results.Ok("Document indexed successfully");
    }
);

// Query the knowledge base
app.MapPost(
    "/api/query",
    async (RagPipeline rag, QueryRequest request, CancellationToken ct) =>
    {
        var answer = await rag.QueryAsync(request.Question, ct);
        return Results.Ok(new { Answer = answer });
    }
);

app.Run();

public record DocumentUploadRequest(string FileName, string Content);

public record QueryRequest(string Question);
