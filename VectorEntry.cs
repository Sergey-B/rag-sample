public class VectorEntry
{
    public required string Id { get; init; }
    public required string Text { get; init; }
    public required float[] Embedding { get; init; }
    public required Dictionary<string, string> Metadata { get; init; }
}