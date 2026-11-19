using Microsoft.Extensions.Logging;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Registry;

namespace SmartDocs.UnitTests.Ingestion;

/// <summary>A fresh directory under the temp folder, deleted on dispose.</summary>
internal sealed class TempDirectory : IDisposable
{
    public TempDirectory() =>
        Path = Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "smartdocs-registry-" + Guid.NewGuid().ToString("N"))).FullName;

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
            // A watcher handle can outlive the test by a moment; the temp folder is cleaned eventually.
        }
    }
}

/// <summary>Logger that keeps every entry, for asserting warnings.</summary>
internal sealed class CapturingLogger : ILogger
{
    public List<(LogLevel Level, string Message)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (Entries)
        {
            Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}

/// <summary>Builders for registry records.</summary>
internal static class RegistryFixtures
{
    public static readonly ParserIdentity Parser = new("markdown-frontmatter", "2.0.0");

    public static DocumentKey Key(string tenant = "tenant-a", string document = "doc-1", string generation = "gen-0") =>
        new(generation, tenant, document);

    public static DocumentRevision Revision(DocumentKey key, long sequence, string content, string? accessGroup = null)
    {
        var sha = ContentHash.Sha256Hex(content);
        return new DocumentRevision(
            key.TenantId, key.DocumentId, sequence,
            RevisionFingerprint.VersionOf(sha, Parser, key.TenantId, accessGroup, "Internal"),
            sha, $"file:///{key.DocumentId}.md", Parser, accessGroup, "Internal",
            new DateTimeOffset(2026, 11, 19, 0, 0, 0, TimeSpan.Zero));
    }

    public static RevisionEntry Entry(DocumentRevision revision, int chunks) =>
        new(revision, PublicationState.Prepared,
            [.. Enumerable.Range(0, chunks).Select(i => new ChunkManifestEntry(
                $"{revision.DocumentId}#{i}",
                new StorageKey(revision.TenantId, $"{revision.DocumentId}#{i}", revision.Version),
                ContentHash.Sha256Hex($"{revision.Version}-{i}"),
                new EvidenceLocator(i * 10, i * 10 + 10, PageNumber: 1)))],
            DateTimeOffset.MinValue);

    /// <summary>Prepare, validate and publish one revision; returns the record revision after the publish.</summary>
    public static async Task<long> PublishAsync(IDocumentRegistry registry, DocumentKey key, long sequence, string content, int chunks = 2)
    {
        var record = await registry.GetAsync(key);
        var revision = Revision(key, sequence, content);
        var prepared = await registry.RecordPreparedAsync(key, Entry(revision, chunks), record?.Revision ?? 0);
        Assert.True(prepared.Succeeded, prepared.Conflict);
        var validated = await registry.SetStateAsync(key, revision.Version, PublicationState.Validated, prepared.Revision);
        Assert.True(validated.Succeeded, validated.Conflict);
        var published = await registry.PublishAsync(key, revision.Version, validated.Revision);
        Assert.True(published.Succeeded, published.Conflict);
        return published.Revision;
    }
}
