namespace AgctorSDK.Core.Rag;

public sealed class GraphRagZeroOptions
{
    public string DatabasePath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Agctor", "topic-graph.db");

    // A separate opt-in for embedding an entire workspace. Never inherit a remote chat endpoint.
    public string? EmbeddingModel { get; set; }
    public int OllamaPort { get; set; } = 11434;
}
