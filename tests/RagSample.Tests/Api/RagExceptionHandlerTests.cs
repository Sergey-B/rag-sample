using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace RagSample.Tests.Api;

public class RagExceptionHandlerTests
{
    [Fact]
    public async Task TryHandleAsync_ArgumentException_Writes400ProblemDetails()
    {
        // Arrange
        var context = new DefaultHttpContext
        {
            Response = { Body = new MemoryStream() },
        };
        var handler = new RagExceptionHandler(NullLogger<RagExceptionHandler>.Instance);
        var exception = new ArgumentException("Question must not be empty.", "question");

        // Act
        var handled = await handler.TryHandleAsync(context, exception, CancellationToken.None);

        // Assert: the client mistake is a 400 with a readable reason.
        Assert.True(handled);
        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        var json = await reader.ReadToEndAsync();
        Assert.Contains("Invalid request", json);
        Assert.Contains("Question must not be empty.", json);
    }

    [Fact]
    public async Task TryHandleAsync_ArgumentException_DetailExcludesParameterName()
    {
        // Arrange: .NET appends "(Parameter 'x')" to the message when a paramName
        // is set — internal names must not leak into the API response.
        var context = new DefaultHttpContext
        {
            Response = { Body = new MemoryStream() },
        };
        var handler = new RagExceptionHandler(NullLogger<RagExceptionHandler>.Instance);
        var exception = new ArgumentException("Question must not be empty.", "question");

        // Act
        await handler.TryHandleAsync(context, exception, CancellationToken.None);

        // Assert
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        var json = await reader.ReadToEndAsync();
        Assert.DoesNotContain("(Parameter", json);
        Assert.Contains("Question must not be empty.", json);
    }

    [Fact]
    public async Task TryHandleAsync_OtherException_IsNotHandled()
    {
        // Arrange
        var context = new DefaultHttpContext();
        var handler = new RagExceptionHandler(NullLogger<RagExceptionHandler>.Instance);

        // Act
        var handled = await handler.TryHandleAsync(
            context, new InvalidOperationException("database exploded"), CancellationToken.None
        );

        // Assert: server-side failures fall through to the default 500 handling.
        Assert.False(handled);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
    }
}
