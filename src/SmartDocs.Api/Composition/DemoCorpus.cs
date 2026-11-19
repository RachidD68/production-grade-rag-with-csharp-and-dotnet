using SmartDocs.Core.Documents;

namespace SmartDocs.Api.Composition;

/// <summary>
/// The five Chapter 1 HR snippets the <c>in-memory-demo</c> backend serves; OfflineDemo
/// publishes them into its first generation at startup, as tenant <c>contoso-demo</c>. Each
/// snippet is its own single-chunk document, so its chunk spans the whole text
/// (<c>StartCharOffset</c> 0, <c>EndCharOffset</c> = text length) and a
/// document-level metric counts it once. Where a snippet states the same policy as
/// <c>tools/eval-runner/EvalCorpus.cs</c>, it uses the same document id and the same
/// figures (parental leave: sixteen weeks).
/// </summary>
public static class DemoCorpus
{
    private static readonly (string DocumentId, string Title, string Text)[] Snippets =
    [
        ("hr-vacation", "Annual Vacation Policy",
            "Employees at the Montreal office receive 20 paid vacation days per fiscal year, accrued monthly."),
        ("hr-sick", "Sick Leave Policy",
            "Sick leave is unlimited for employees in good standing; please notify your manager within 24 hours."),
        ("hr-remote", "Remote Work Policy",
            "Remote work is allowed up to 3 days per week with prior manager approval."),
        ("hr-reviews", "Performance Review Cycle",
            "Annual performance reviews occur in March; salary adjustments take effect on May 1."),
        ("hr-parental", "Parental Leave Policy",
            "Parental leave provides 16 weeks of fully paid time off, available to all primary and secondary caregivers."),
    ];

    /// <summary>Build the demo chunks: one document per snippet, offsets covering the whole text.</summary>
    public static IReadOnlyList<DocumentChunk> BuildChunks()
    {
        var chunks = new List<DocumentChunk>(Snippets.Length);
        foreach (var (documentId, title, text) in Snippets)
        {
            var metadata = new DocumentMetadata(
                Id: documentId, Silo: "hr-policies", Department: "HR", Office: "Montreal",
                ConfidentialityLevel: "Internal", DocumentType: "Policy", FiscalYear: 2026,
                Author: "SmartDocs", LastModified: new DateOnly(2026, 1, 1), Title: title);
            chunks.Add(new DocumentChunk(
                ChunkId: $"{documentId}#0", DocumentId: documentId, ChunkIndex: 0, Text: text,
                StartCharOffset: 0, EndCharOffset: text.Length, Metadata: metadata));
        }
        return chunks;
    }
}
