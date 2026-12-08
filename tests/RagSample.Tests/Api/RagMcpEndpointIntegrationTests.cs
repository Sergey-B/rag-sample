using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace RagSample.Tests.Api;

/// <summary>
/// Speaks raw MCP JSON-RPC over the Streamable HTTP endpoint, with the OpenAI
/// clients replaced by the test doubles so the flow is hermetic: the fake
/// embedding generator produces 2-dimensional vectors, hence the matching
/// embedding-dimension setting (unknown model skips the dimensions check).
/// </summary>
[Collection("PgVector")]
public class RagMcpEndpointIntegrationTests : IAsyncLifetime
{
    private readonly PgContainerFixture _fx;
    private WebApplicationFactory<Program>? _factory;

    public RagMcpEndpointIntegrationTests(PgContainerFixture fx) => _fx = fx;

    public async Task InitializeAsync()
    {
        Skip.IfNot(DockerGuard.Available, "Docker is not available");
        await _fx.EnsureStartedAsync();

        // Fresh table per test: integration tests share one database.
        await using (var connection = await _fx.DataSource.OpenConnectionAsync())
        {
            await new Npgsql.NpgsqlCommand(
                "DROP TABLE IF EXISTS document_embeddings", connection
            ).ExecuteNonQueryAsync();
        }

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:Postgres", _fx.ConnectionString);
            builder.UseSetting("OpenAI:ApiKey", "test-key");
            // Unknown model skips the dimensions check; the fake generator
            // produces 2-dimensional vectors.
            builder.UseSetting("OpenAI:EmbeddingModel", "my-custom-embedding");
            builder.UseSetting("OpenAI:EmbeddingDimensions", "2");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IChatClient>();
                services.AddSingleton<IChatClient>(ChatClientDouble.Create().Client);
                services.RemoveAll<IEmbeddingGenerator<string, Embedding<float>>>();
                services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(
                    EmbeddingGeneratorDouble.Create().Generator
                );
            });
        });
    }

    public Task DisposeAsync()
    {
        _factory?.Dispose();
        return Task.CompletedTask;
    }

    private HttpClient Client =>
        _factory?.CreateClient() ?? throw new InvalidOperationException("Factory not initialized");

    private static async Task<(HttpResponseMessage Response, JsonElement Json)> PostRpcAsync(
        HttpClient client, string? sessionId, object body
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (sessionId is not null)
        {
            request.Headers.Add("Mcp-Session-Id", sessionId);
        }

        var response = await client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();

        if (string.IsNullOrWhiteSpace(raw))
        {
            return (response, JsonDocument.Parse("{}").RootElement.Clone());
        }

        // The transport may reply with JSON or an SSE stream of data lines.
        var payload = raw.Contains("data:")
            ? raw.Split('\n').First(line => line.StartsWith("data:"))["data:".Length..].Trim()
            : raw.Trim();
        return (response, JsonDocument.Parse(payload).RootElement.Clone());
    }

    [SkippableFact]
    public async Task McpEndpoint_HandshakeToolsListAndToolCalls_Work()
    {
        // Act 1: initialize handshake — server identity + session id.
        var (initResponse, initJson) = await PostRpcAsync(Client, null, new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "initialize",
            @params = new
            {
                protocolVersion = "2025-06-18",
                capabilities = new { },
                clientInfo = new { name = "integration-test", version = "1.0" },
            },
        });

        Assert.True(initResponse.IsSuccessStatusCode, await initResponse.Content.ReadAsStringAsync());
        Assert.Equal("rag-sample", initJson.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());
        var sessionId = initResponse.Headers.TryGetValues("Mcp-Session-Id", out var values)
            ? values.First()
            : throw new InvalidOperationException("Mcp-Session-Id header missing on initialize response");

        // Act 2: initialized notification (accepted, no body).
        var (notifResponse, _) = await PostRpcAsync(Client, sessionId, new
        {
            jsonrpc = "2.0",
            method = "notifications/initialized",
        });
        Assert.True(
            notifResponse.IsSuccessStatusCode || (int)notifResponse.StatusCode == 202,
            "notifications/initialized must be accepted"
        );

        // Act 3: tools/list — exactly the two RAG tools.
        var (listResponse, listJson) = await PostRpcAsync(Client, sessionId, new
        {
            jsonrpc = "2.0", id = 2, method = "tools/list",
        });
        Assert.True(listResponse.IsSuccessStatusCode, await listResponse.Content.ReadAsStringAsync());
        var tools = listJson.GetProperty("result").GetProperty("tools");
        var names = tools.EnumerateArray()
            .Select(t => t.GetProperty("name").GetString())
            .ToList();
        Assert.Contains("rag_query", names);
        Assert.Contains("rag_index_document", names);
        Assert.Equal(2, names.Count);

        // Act 4: tools/call rag_index_document — indexing through MCP.
        var (indexResponse, indexJson) = await PostRpcAsync(Client, sessionId, new
        {
            jsonrpc = "2.0", id = 3, method = "tools/call",
            @params = new
            {
                name = "rag_index_document",
                arguments = new
                {
                    fileName = "notes.txt",
                    content = "Alpha replication lag. Beta pgvector indexes.",
                    docId = "notes",
                },
            },
        });
        Assert.True(indexResponse.IsSuccessStatusCode, await indexResponse.Content.ReadAsStringAsync());
        var indexResult = indexJson.GetProperty("result");
        Assert.False(indexResult.TryGetProperty("isError", out var ie) && ie.GetBoolean());
        Assert.Equal(
            "Document indexed successfully",
            indexResult.GetProperty("content").EnumerateArray().First().GetProperty("text").GetString()
        );

        // Act 5: tools/call rag_query — grounded answer from the fake chat.
        var (queryResponse, queryJson) = await PostRpcAsync(Client, sessionId, new
        {
            jsonrpc = "2.0", id = 4, method = "tools/call",
            @params = new
            {
                name = "rag_query",
                arguments = new { question = "replication lag" },
            },
        });
        Assert.True(queryResponse.IsSuccessStatusCode, await queryResponse.Content.ReadAsStringAsync());
        var queryResult = queryJson.GetProperty("result");
        Assert.False(queryResult.TryGetProperty("isError", out var qe) && qe.GetBoolean());
        var answerText = queryResult.GetProperty("content").EnumerateArray().First().GetProperty("text").GetString();
        Assert.Contains("fake answer", answerText);
        // Sources ride the serialized RagResponse (HTTP use-case shape).
        Assert.Contains("notes.txt", answerText);
    }

    [SkippableFact]
    public async Task McpEndpoint_InvalidToolArguments_ToolErrorSessionSurvives()
    {
        // Arrange: session established, document indexed.
        var (initResponse, _) = await PostRpcAsync(Client, null, new
        {
            jsonrpc = "2.0", id = 1, method = "initialize",
            @params = new
            {
                protocolVersion = "2025-06-18",
                capabilities = new { },
                clientInfo = new { name = "integration-test", version = "1.0" },
            },
        });
        var sessionId = initResponse.Headers.TryGetValues("Mcp-Session-Id", out var v)
            ? v.First()
            : throw new InvalidOperationException("Mcp-Session-Id header missing");

        // Act: blank question — the engine guard must surface as a tool error,
        // not a transport failure.
        var (errorResponse, errorJson) = await PostRpcAsync(Client, sessionId, new
        {
            jsonrpc = "2.0", id = 2, method = "tools/call",
            @params = new { name = "rag_query", arguments = new { question = "   " } },
        });

        // Assert: transport-level success with a tool-level error result.
        Assert.True(errorResponse.IsSuccessStatusCode, await errorResponse.Content.ReadAsStringAsync());
        var result = errorJson.GetProperty("result");
        Assert.True(result.TryGetProperty("isError", out var isErr) && isErr.GetBoolean());

        // The session survives: a follow-up call still works.
        var (followUpResponse, followUpJson) = await PostRpcAsync(Client, sessionId, new
        {
            jsonrpc = "2.0", id = 3, method = "tools/list",
        });
        Assert.True(followUpResponse.IsSuccessStatusCode, await followUpResponse.Content.ReadAsStringAsync());
        Assert.True(followUpJson.GetProperty("result").TryGetProperty("tools", out _));
    }
}
