using SmartDocs.Core.Abstractions;

namespace SmartDocs.Core.Generations;

/// <summary>
/// Reference <see cref="IGenerationIndexProvisioner"/> over a store factory (for
/// example <c>name =&gt; new InMemoryVectorStore(name)</c>). It keeps one store per
/// physical index name.
/// </summary>
public sealed class InMemoryGenerationIndexProvisioner : IGenerationIndexProvisioner
{
    private readonly Func<string, IVectorStore> _factory;
    private readonly Dictionary<string, IVectorStore> _stores = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    /// <summary>Create the provisioner.</summary>
    /// <param name="factory">Builds the store of a physical index name.</param>
    public InMemoryGenerationIndexProvisioner(Func<string, IVectorStore> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _factory = factory;
    }

    /// <summary>
    /// Register an existing store under its <see cref="IVectorStore.CollectionName"/>,
    /// so a seeded generation that names it can be opened.
    /// </summary>
    public void Attach(IVectorStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        lock (_lock)
        {
            if (!_stores.TryAdd(store.CollectionName, store))
            {
                throw new InvalidOperationException($"Physical index '{store.CollectionName}' is already provisioned.");
            }
        }
    }

    /// <inheritdoc />
    public async Task<IVectorStore> CreateAsync(IndexGeneration generation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(generation);
        IVectorStore store;
        lock (_lock)
        {
            if (_stores.ContainsKey(generation.PhysicalIndexName))
            {
                throw new InvalidOperationException($"Physical index '{generation.PhysicalIndexName}' already exists.");
            }
            store = _factory(generation.PhysicalIndexName);
            _stores[generation.PhysicalIndexName] = store;
        }
        await store.EnsureCollectionExistsAsync(cancellationToken).ConfigureAwait(false);
        return store;
    }

    /// <inheritdoc />
    public IVectorStore Open(IndexGeneration generation)
    {
        ArgumentNullException.ThrowIfNull(generation);
        lock (_lock)
        {
            return _stores.TryGetValue(generation.PhysicalIndexName, out var store)
                ? store
                : throw new InvalidOperationException(
                    $"Physical index '{generation.PhysicalIndexName}' of generation '{generation.Id}' is not provisioned; Open never creates one.");
        }
    }

    /// <inheritdoc />
    /// <returns>Whether a store is provisioned under the generation's physical index name; never <see langword="null"/>.</returns>
    public ValueTask<bool?> ExistsAsync(IndexGeneration generation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(generation);
        lock (_lock)
        {
            return ValueTask.FromResult<bool?>(_stores.ContainsKey(generation.PhysicalIndexName));
        }
    }

    /// <inheritdoc />
    public Task DropAsync(IndexGeneration generation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(generation);
        lock (_lock)
        {
            _stores.Remove(generation.PhysicalIndexName);
        }
        return Task.CompletedTask;
    }
}
