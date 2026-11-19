using SmartDocs.Core.Documents;

namespace SmartDocs.Core.Registry;

/// <summary>A document's published version changed.</summary>
/// <param name="Key">The document.</param>
/// <param name="NewVersion">The version now published; <see langword="null"/> after a delete.</param>
/// <param name="PreviousVersion">The version published before; <see langword="null"/> on first publish.</param>
/// <param name="SupersededStorageKeys">The rows of the previous version, now superseded.</param>
public sealed record DocumentPublished(
    DocumentKey Key,
    string? NewVersion,
    string? PreviousVersion,
    IReadOnlyList<StorageKey> SupersededStorageKeys);

/// <summary>Told about every publication change (cache invalidation, audit).</summary>
public interface IPublicationObserver
{
    /// <summary>Called after the registry recorded <paramref name="change"/>.</summary>
    ValueTask OnPublishedAsync(DocumentPublished change, CancellationToken cancellationToken = default);
}
