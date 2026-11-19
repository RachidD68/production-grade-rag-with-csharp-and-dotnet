using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Registry;
using SmartDocs.Ingestion.Generations;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.UnitTests.Generations;

/// <summary>An in-memory lifecycle with a mutable clock: one place to build generations in tests.</summary>
internal sealed class LifecycleHarness
{
    public LifecycleHarness(
        IActiveGenerationPointer? pointer = null,
        IEnumerable<IGenerationGate>? gates = null,
        GenerationLifecycleOptions? options = null,
        Func<IIndexGenerationRegistry, IIndexGenerationRegistry>? wrapRegistry = null,
        Func<IGenerationIndexProvisioner, IIndexGenerationRegistry, IGenerationIndexProvisioner>? wrapProvisioner = null)
    {
        Time = new MutableTimeProvider(GenerationFixtures.Start);
        Registry = new InMemoryIndexGenerationRegistry("docs", Time);
        Pointer = pointer ?? new InMemoryActiveGenerationPointer();
        Provisioner = new InMemoryGenerationIndexProvisioner(name => new InMemoryVectorStore(name));
        Erasures = new InMemoryErasureTombstoneLog();
        Documents = new InMemoryDocumentRegistry(Time);
        Lifecycle = new IndexGenerationLifecycle(
            wrapRegistry?.Invoke(Registry) ?? Registry,
            Pointer,
            wrapProvisioner?.Invoke(Provisioner, Registry) ?? Provisioner,
            Erasures,
            Documents,
            gates,
            options,
            Time);
    }

    public MutableTimeProvider Time { get; }

    public InMemoryIndexGenerationRegistry Registry { get; }

    public IActiveGenerationPointer Pointer { get; }

    public InMemoryGenerationIndexProvisioner Provisioner { get; }

    public InMemoryErasureTombstoneLog Erasures { get; }

    public InMemoryDocumentRegistry Documents { get; }

    public IndexGenerationLifecycle Lifecycle { get; }

    /// <summary>Discover and start preparing a generation.</summary>
    public async Task<(IndexGeneration Generation, IVectorStore Store)> PreparingAsync()
    {
        var discovered = await Lifecycle.DiscoverAsync(GenerationFixtures.Spec);
        return await Lifecycle.BeginPreparingAsync(discovered.Id);
    }

    /// <summary>A Ready generation holding one document per text (tenant-a, doc-1, doc-2...).</summary>
    public async Task<IndexGeneration> ReadyAsync(params string[] texts)
    {
        var (generation, store) = await PreparingAsync();
        for (var i = 0; i < texts.Length; i++)
        {
            await GenerationFixtures.SeedDocumentAsync(Documents, store, generation.Id, "tenant-a", $"doc-{i + 1}", texts[i], Time.GetUtcNow());
        }
        var validated = await Lifecycle.ValidateAsync(generation.Id);
        Assert.Equal(IndexGenerationState.Ready, validated.State);
        return validated;
    }

    public async Task<IndexGeneration> PublishedAsync(params string[] texts)
    {
        var ready = await ReadyAsync(texts);
        return await Lifecycle.PublishAsync(ready.Id, await Pointer.ReadAsync());
    }

    public async Task<IndexGeneration> GetAsync(string id) => (await Registry.GetAsync(id))!;

    public Task<IReadOnlyList<string>> TextsAsync(IndexGeneration generation) =>
        GenerationFixtures.TextsAsync(Provisioner.Open(generation));
}
