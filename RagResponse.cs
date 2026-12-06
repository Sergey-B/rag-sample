public class RagResponse
{
    public string Answer { get; set; } = string.Empty;
    public List<SourceReference> Sources { get; set; } = new();
}

public class SourceReference
{
    public string DocumentName { get; set; } = string.Empty;
    public int ChunkIndex { get; set; }
    public double Relevance { get; set; }
}
