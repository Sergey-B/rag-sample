using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using RagSample.Core;
using RagSample.Domain;

namespace RagSample.Api;

public static class RagEndpoints
{
    public static void MapRagEndpoints(this WebApplication app)
    {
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
            async (RagPipeline rag, QueryRequest request, CancellationToken ct) =>
            {
                var answer = await rag.QueryAsync(request.Question, ct);
                return Results.Ok(answer);
            }
        );
    }
}

public record DocumentUploadRequest(string FileName, string Content, string? DocId = null);

public record QueryRequest(string Question);
