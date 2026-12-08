using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Npgsql;
using OpenAI;
using RagSample.Core;
using RagSample.Retrieval;
using RagSample.Storage;
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Reflection;

/// <summary>
/// Composition glue: how the RAG application is wired together. Config
/// validation and the middleware pipeline stay in Program.cs — the former is
/// the first thing to read when the app does not start, the latter has
/// order-sensitive behavior.
/// </summary>
public static class RagServiceCollectionExtensions
{
    public static IServiceCollection AddRagServices(
        this IServiceCollection services,
        string connectionString,
        RetrievalSettings retrievalSettings,
        EmbeddingSettings embeddingSettings,
        FullTextSettings fullTextSettings,
        string apiKey,
        string chatModel,
        string embeddingModel,
        string? proxy = null
    )
    {
        // Direct connection by default; when a proxy is configured (region
        // restrictions), both chat and embedding clients are built from one
        // proxy-routed OpenAIClient — env vars cannot carry socks5://, so the
        // transport is wired explicitly.
        var clientOptions = new OpenAIClientOptions();
        if (proxy is not null)
        {
            clientOptions.Transport = new HttpClientPipelineTransport(
                new HttpClient(
                    new SocketsHttpHandler { Proxy = new WebProxy(proxy), UseCookies = false }
                )
            );
        }
        var openAiClient = new OpenAIClient(new ApiKeyCredential(apiKey), clientOptions);

        // UseLogging writes prompts (including indexed document text) to the log.
        // Muted by default via Logging:LogLevel "Microsoft.Extensions.AI": "Warning"
        // (see appsettings.example.json) — raise to Debug only for debugging.
        services.AddChatClient(openAiClient.GetChatClient(chatModel).AsIChatClient()).UseLogging();

        services.AddEmbeddingGenerator(
            openAiClient.GetEmbeddingClient(embeddingModel).AsIEmbeddingGenerator()
        ).UseLogging();

        // UseVector() (from the Pgvector.Npgsql namespace) teaches Npgsql
        // to map Vector parameters. Without it, every Vector parameter throws.
        var dataSourceBuilder = new NpgsqlDataSourceBuilder(connectionString);
        dataSourceBuilder.UseVector();
        var dataSource = dataSourceBuilder.Build();

        services.AddSingleton(dataSource);
        services.AddSingleton(retrievalSettings);
        services.AddSingleton(embeddingSettings);
        services.AddSingleton(new DocumentEmbeddingsSchema(dataSource, embeddingSettings, fullTextSettings));
        services.AddSingleton<PgVectorStore>(sp => new PgVectorStore(
            sp.GetRequiredService<NpgsqlDataSource>(),
            fullTextSettings.Language,
            sp.GetRequiredService<ILogger<PgVectorStore>>()
        ));
        services.AddSingleton<IVectorStore>(sp => sp.GetRequiredService<PgVectorStore>());
        services.AddSingleton<DocumentChunker>();
        services.AddScoped<IndexingEngine>();
        services.AddScoped<RetrievalEngine>();
        services.AddScoped<AnswerComposer>();
        services.AddScoped<ReRanker>();
        services.AddScoped<RagPipeline>();

        // MCP server: tools are discovered from this assembly (Api.RagMcpTools)
        // and activated per invocation with services from the request scope,
        // so the scoped RagPipeline resolves naturally.
        services.AddMcpServer(options =>
        {
            var assembly = typeof(RagServiceCollectionExtensions).Assembly;
            options.ServerInfo = new Implementation
            {
                Name = "rag-sample",
                Version = assembly.GetName().Version?.ToString() ?? "0.0.0",
            };
        }).WithToolsFromAssembly().WithHttpTransport(options =>
        {
            // Classic MCP flow: initialize handshake + Mcp-Session-Id. The SDK
            // default is stateless, which serves only the 2026-07-28 protocol
            // (no tools/list) and would strand current MCP clients; a single
            // app instance trivially satisfies session affinity.
            options.SessionMode = HttpServerSessionMode.Stateful;
        });

        return services;
    }
}
