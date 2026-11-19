using System.Collections.Frozen;

namespace SmartDocs.Agents;

/// <summary>
/// Reference: the names of the SmartDocs agent tools. The retrieval tool guard
/// (<see cref="Guardrails.RetrievalToolGuardExtensions"/>) refuses a call to any name in
/// <see cref="RetrievalToolNames"/> that has no authorized <c>RetrievalContext</c>.
/// </summary>
public static class SmartDocsAgentTools
{
    /// <summary>Dense vector search over the SmartDocs knowledge base.</summary>
    public const string VectorSearch = "vector_search";

    /// <summary>Knowledge-graph traversal.</summary>
    public const string GraphSearch = "graph_search";

    /// <summary>Public web search. It reads no tenant data, so it is not a retrieval tool for the guard.</summary>
    public const string WebSearch = "web_search";

    /// <summary>The tools that read tenant evidence and therefore need an authorized context.</summary>
    public static IReadOnlySet<string> RetrievalToolNames { get; } =
        new[] { VectorSearch, GraphSearch }.ToFrozenSet(StringComparer.Ordinal);
}
