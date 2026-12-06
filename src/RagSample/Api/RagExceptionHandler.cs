using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace RagSample.Api;

/// <summary>
/// Maps client-side validation failures (guard clauses in the pipeline) to a
/// 400 ProblemDetails response. Everything else falls through to the default
/// 500 handling — server-side failures must not leak their details.
/// </summary>
public sealed class RagExceptionHandler(ILogger<RagExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(
        HttpContext context, Exception exception, CancellationToken cancellationToken
    )
    {
        if (exception is not ArgumentException argumentException)
        {
            return false;
        }

        logger.LogWarning("Rejected request: {Message}", argumentException.Message);

        // ArgumentException appends "(Parameter 'x')" to the message when a
        // paramName is set — internal names must not leak into the response.
        var detail = argumentException.Message;
        var parameterSuffix = detail.IndexOf(" (Parameter '", StringComparison.Ordinal);
        if (parameterSuffix > 0)
        {
            detail = detail[..parameterSuffix];
        }

        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsJsonAsync(
            new ProblemDetails
            {
                Status = StatusCodes.Status400BadRequest,
                Title = "Invalid request",
                Detail = detail,
            },
            cancellationToken
        );

        return true;
    }
}
