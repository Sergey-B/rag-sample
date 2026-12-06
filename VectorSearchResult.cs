public class VectorSearchResult
{
    public required string Id { get; init; }
    public required string Text { get; init; }
    public required Dictionary<string, string> Metadata { get; init; }
    public required double Similarity { get; init; }
}
