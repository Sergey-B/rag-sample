using System.ComponentModel;
using ModelContextProtocol.Server;
using RagSample.Core;
using RagSample.Domain;

namespace RagSample.Api;

/// <summary>
/// MCP tools exposing the pipeline to LLM hosts: query the knowledge base
/// and index documents. The contracts mirror the HTTP use-cases (RagEndpoints);
/// validation throws the same ArgumentException guards, which the MCP SDK
/// converts into tool-level error results instead of HTTP ProblemDetails.
/// An instance is activated per tool invocation, so the scoped RagPipeline
/// resolves from the request's DI scope.
/// </summary>
[McpServerToolType]
public class RagMcpTools(RagPipeline rag)
{
    /// <summary>
    /// Same use-case result as <c>POST /api/query</c>: the grounded answer and
    /// the source references of the chunks actually included in the context.
    /// An empty knowledge base returns the shared no-context answer without a
    /// chat-model round-trip (the pipeline short-circuits).
    /// </summary>
    [McpServerTool(Name = "rag_query", Title = "Query the knowledge base",
        ReadOnly = true, OpenWorld = true)]
    [Description(
        "Answer a question from the indexed knowledge base. Returns the grounded " +
        "answer plus the source references (document name, chunk index, relevance) " +
        "of the chunks used. When nothing relevant is indexed, returns a " +
        "'no information' answer with no sources."
    )]
    public async Task<RagResponse> QueryAsync(
        [Description("The question to answer from the indexed knowledge base")]
        string question,
        CancellationToken cancellationToken
    ) => await rag.QueryAsync(question, cancellationToken);

    /// <summary>
    /// Same use-case as <c>POST /api/documents</c>: chunk → embed → atomic
    /// replace. A missing docId falls back to the file name; re-indexing the
    /// same id replaces the previous version atomically.
    /// </summary>
    [McpServerTool(Name = "rag_index_document", Title = "Index a document",
        Destructive = true, Idempotent = true, OpenWorld = true)]
    [Description(
        "Add a document to the knowledge base, or atomically replace a previously " +
        "indexed version with the same document id."
    )]
    public async Task<string> IndexAsync(
        [Description("Display name of the document; also used as the doc id when docId is omitted")]
        string fileName,
        [Description("Full text content to chunk and index")]
        string content,
        [Description("Optional document id; re-indexing the same id replaces the previous version")]
        string? docId = null,
        CancellationToken cancellationToken = default
    )
    {
        var resolvedDocId = string.IsNullOrWhiteSpace(docId) ? fileName : docId;
        await rag.IndexDocumentAsync(new Document(resolvedDocId, fileName, content), cancellationToken);
        return "Document indexed successfully";
    }
}
