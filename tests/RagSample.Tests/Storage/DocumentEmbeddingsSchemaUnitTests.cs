namespace RagSample.Tests.Storage;

public class DocumentEmbeddingsSchemaUnitTests
{
    [Theory]
    [InlineData("vector(1536)", 1536)]
    [InlineData("vector(100)", 100)]
    [InlineData("vector", null)]
    [InlineData("vector(1536)[]", null)]
    public void ParseVectorDimension_ParsesFormatTypeOutput(string formattedType, int? expected)
    {
        // Act & Assert
        Assert.Equal(expected, DocumentEmbeddingsSchema.ParseVectorDimension(formattedType));
    }
}
