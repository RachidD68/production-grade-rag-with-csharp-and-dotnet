// BROKEN ON PURPOSE (failure lab "stale-generation", Chapter 28).
//
// The defect it reproduces: a reader that opens the ALIAS (the logical index name)
// and keeps the first thing it resolved. It is the singleton that, at its first
// query, asked "which collection is 'smartdocs' today?", opened that collection and
// held on to the handle: a vector-store client built once in DI, a connection cached
// per name, or a repository that memoizes its index. Publishing a new generation
// moves the alias, but this reader never asks again, so every later request, even a
// cache miss, is answered from the old generation until the process restarts.
//
// The fix is request-time pinning (src/SmartDocs.Retrieval/Authorization/
// GenerationRoutingVectorStore.cs): the IRetrievalScopeFactory resolves the active
// pointer once per request and pins the generation and its physical index in the
// RetrievalContext; the routing store opens that physical index. Readers never open
// the alias name. Never compose this type outside the lab.
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;
using SmartDocs.Core.Generations;

namespace SmartDocs.FailureLabs.Broken;

/// <summary>
/// Resolves the active generation on its first search and serves every later search
/// from that generation's index. Broken by design; reference only.
/// </summary>
internal sealed class FirstResolutionAliasStore(
    IActiveGenerationPointer pointer,
    IIndexGenerationRegistry generations,
    IGenerationIndexProvisioner provisioner,
    string alias = "smartdocs") : IVectorStore
{
    private readonly IActiveGenerationPointer _pointer = pointer ?? throw new ArgumentNullException(nameof(pointer));
    private readonly IIndexGenerationRegistry _generations = generations ?? throw new ArgumentNullException(nameof(generations));
    private readonly IGenerationIndexProvisioner _provisioner = provisioner ?? throw new ArgumentNullException(nameof(provisioner));
    private Task<IVectorStore>? _resolved;
    private readonly Lock _lock = new();

    /// <summary>The generation the first search resolved, or <see langword="null"/> before it.</summary>
    public string? ResolvedGeneration { get; private set; }

    public string CollectionName => alias;

    public Task EnsureCollectionExistsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task UpsertAsync(IEnumerable<EmbeddedChunk> chunks, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The lab's reader does not write.");

    public async Task<IReadOnlyList<RetrievalResult>> SearchAsync(
        ReadOnlyMemory<float> queryVector, int topK, MetadataFilter? filter = null, CancellationToken cancellationToken = default)
    {
        var store = await ResolveOnceAsync(cancellationToken).ConfigureAwait(false);
        return await store.SearchAsync(queryVector, topK, filter, cancellationToken).ConfigureAwait(false);
    }

    public Task DeleteAsync(IEnumerable<string> chunkIds, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The lab's reader does not write.");

    public Task DeleteByStorageKeyAsync(IEnumerable<StorageKey> keys, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The lab's reader does not write.");

    // THE DEFECT: the alias is resolved once and the handle is kept for the process lifetime.
    private Task<IVectorStore> ResolveOnceAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            return _resolved ??= ResolveAsync(cancellationToken);
        }
    }

    private async Task<IVectorStore> ResolveAsync(CancellationToken cancellationToken)
    {
        var active = await _pointer.ReadAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"The alias '{alias}' points nowhere yet.");
        var generation = await _generations.GetAsync(active.GenerationId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Generation '{active.GenerationId}' is not registered.");
        ResolvedGeneration = generation.Id;
        return _provisioner.Open(generation);
    }
}
