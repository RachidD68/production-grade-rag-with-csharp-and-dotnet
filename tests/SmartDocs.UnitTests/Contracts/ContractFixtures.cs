using SmartDocs.Core.Documents;

namespace SmartDocs.UnitTests.Contracts;

/// <summary>Small builders shared by the contract tests.</summary>
internal static class ContractFixtures
{
    public static DocumentMetadata Meta(
        string documentId = "doc-1",
        string level = "Internal",
        string office = "Paris",
        string silo = "hr-policies",
        string? tenant = "tenant-a",
        string? group = null,
        string? version = null,
        string? generation = null) =>
        new(documentId, silo, "HR", office, level, "Policy", 2026, "author",
            new DateOnly(2026, 1, 1), "Title " + documentId)
        {
            TenantId = tenant,
            AccessGroup = group,
            DocumentVersion = version,
            IndexGeneration = generation,
        };

    public static DocumentChunk Chunk(DocumentMetadata metadata, int index = 0, string text = "Remote work is allowed two days a week.") =>
        new($"{metadata.Id}#{index}", metadata.Id, index, text, 10, 10 + text.Length, metadata);
}
