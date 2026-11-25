using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Registry;

namespace SmartDocs.Performance.Caching;

/// <summary>What a <see cref="CacheInvalidationMessage"/> asks every instance to evict.</summary>
public enum CacheInvalidationKind
{
    /// <summary>A document's published version changed: evict the entries that cited its rows in its tenant.</summary>
    DocumentPublished = 0,

    /// <summary>The active index generation moved (publish or rollback): evict every tracked entry.</summary>
    GenerationActivated = 1,

    /// <summary>The instance may have missed messages (a listener reconnected): evict every tracked entry.</summary>
    Resync = 2,
}

/// <summary>
/// One invalidation broadcast to every API instance. A document message names the tenant,
/// the document and the superseded rows; each instance resolves them against its own
/// <see cref="CachedDependencyTracker"/>, because only the instance that stored an entry
/// knows its cache key.
/// </summary>
/// <param name="Kind">What to evict.</param>
/// <param name="Origin">The publishing instance; a relay ignores its own messages (it evicted locally first).</param>
/// <param name="TenantId">The document's tenant (<see cref="CacheInvalidationKind.DocumentPublished"/>).</param>
/// <param name="DocumentId">The document (<see cref="CacheInvalidationKind.DocumentPublished"/>).</param>
/// <param name="SupersededStorageKeys">The rows of the previous version; may be dropped from an oversized broadcast.</param>
/// <param name="GenerationId">The generation now active (<see cref="CacheInvalidationKind.GenerationActivated"/>).</param>
public sealed record CacheInvalidationMessage(
    CacheInvalidationKind Kind,
    string Origin,
    string? TenantId = null,
    string? DocumentId = null,
    IReadOnlyList<StorageKey>? SupersededStorageKeys = null,
    string? GenerationId = null)
{
    /// <summary>The message of a publication change.</summary>
    public static CacheInvalidationMessage ForPublication(DocumentPublished change, string origin)
    {
        ArgumentNullException.ThrowIfNull(change);
        return new(CacheInvalidationKind.DocumentPublished, origin, change.Key.TenantId, change.Key.DocumentId, change.SupersededStorageKeys);
    }

    /// <summary>The message of a generation move.</summary>
    public static CacheInvalidationMessage ForGeneration(string generationId, string origin) =>
        new(CacheInvalidationKind.GenerationActivated, origin, GenerationId: generationId);

    /// <summary>
    /// The compact JSON of this message. When it is longer than <paramref name="maxBytes"/>
    /// UTF-8 bytes, the superseded keys are left out: every instance still evicts by
    /// (tenant, document), which covers the rows it registered under that document.
    /// </summary>
    /// <exception cref="InvalidOperationException">Even without the keys the message is too long.</exception>
    public string ToWire(int maxBytes = int.MaxValue)
    {
        var json = Serialize(this);
        if (Encoding.UTF8.GetByteCount(json) <= maxBytes)
        {
            return json;
        }
        json = Serialize(this with { SupersededStorageKeys = null });
        return Encoding.UTF8.GetByteCount(json) <= maxBytes
            ? json
            : throw new InvalidOperationException($"The invalidation message for '{DocumentId}' is over {maxBytes} bytes even without its storage keys.");
    }

    /// <summary>Parse a message written by <see cref="ToWire"/>.</summary>
    /// <exception cref="JsonException">The text is not an invalidation message.</exception>
    public static CacheInvalidationMessage FromWire(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        var wire = JsonSerializer.Deserialize(json, CacheInvalidationJsonContext.Default.WireMessage)
            ?? throw new JsonException("Empty invalidation message.");
        if (string.IsNullOrWhiteSpace(wire.Origin))
        {
            throw new JsonException("The invalidation message has no origin.");
        }
        return new CacheInvalidationMessage(
            wire.Kind, wire.Origin, wire.Tenant, wire.Document,
            wire.Keys?.Select(k => k.Length == 3
                ? new StorageKey(k[0], k[1] ?? throw new JsonException("A storage key has no chunk id."), k[2])
                : throw new JsonException("A storage key is [tenant, chunkId, version].")).ToArray(),
            wire.Generation);
    }

    private static string Serialize(CacheInvalidationMessage m) => JsonSerializer.Serialize(
        new WireMessage(m.Kind, m.Origin, m.TenantId, m.DocumentId,
            m.SupersededStorageKeys?.Select(k => new[] { k.TenantId, k.ChunkId, k.Version }).ToArray(), m.GenerationId),
        CacheInvalidationJsonContext.Default.WireMessage);
}

/// <summary>The JSON shape of a <see cref="CacheInvalidationMessage"/>; storage keys are <c>[tenant, chunkId, version]</c>.</summary>
internal sealed record WireMessage(
    CacheInvalidationKind Kind,
    string Origin,
    string? Tenant,
    string? Document,
    string?[][]? Keys,
    string? Generation);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(WireMessage))]
internal sealed partial class CacheInvalidationJsonContext : JsonSerializerContext;

/// <summary>
/// Carries cache invalidations between the processes that share one cache: the API
/// instances and the reindex job. The default, <see cref="InProcessCacheInvalidationBus"/>,
/// reaches the subscribers of this process only (the first-edition behavior);
/// <see cref="PostgresCacheInvalidationBus"/> broadcasts with PostgreSQL <c>LISTEN/NOTIFY</c>.
/// </summary>
public interface ICacheInvalidationBus
{
    /// <summary><c>in-process</c> or <c>postgres</c>.</summary>
    string Kind { get; }

    /// <summary>Send <paramref name="message"/> to every subscriber of the bus.</summary>
    ValueTask PublishAsync(CacheInvalidationMessage message, CancellationToken cancellationToken = default);

    /// <summary>Receive every message published on the bus until the returned handle is disposed.</summary>
    IDisposable Subscribe(Func<CacheInvalidationMessage, CancellationToken, ValueTask> handler);
}

/// <summary>The default bus: a publish calls every subscriber of this process, in order.</summary>
public sealed class InProcessCacheInvalidationBus : ICacheInvalidationBus
{
    private readonly Lock _gate = new();
    private readonly List<Func<CacheInvalidationMessage, CancellationToken, ValueTask>> _handlers = [];

    /// <inheritdoc />
    public string Kind => "in-process";

    /// <inheritdoc />
    public async ValueTask PublishAsync(CacheInvalidationMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        Func<CacheInvalidationMessage, CancellationToken, ValueTask>[] handlers;
        lock (_gate)
        {
            handlers = [.. _handlers];
        }
        foreach (var handler in handlers)
        {
            await handler(message, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public IDisposable Subscribe(Func<CacheInvalidationMessage, CancellationToken, ValueTask> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        lock (_gate)
        {
            _handlers.Add(handler);
        }
        return new Unsubscriber(() =>
        {
            lock (_gate)
            {
                _handlers.Remove(handler);
            }
        });
    }

    internal sealed class Unsubscriber(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;

        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }
}

/// <summary>
/// Connects one process's <see cref="CacheInvalidator"/> to the bus. A publication observed
/// here is evicted locally at once and then broadcast; a message from another instance is
/// applied to the local caches. Registered as the <see cref="IPublicationObserver"/> of
/// the cache layer, so a <c>DocumentPublicationService</c> in any instance reaches all of them.
/// </summary>
public sealed class CacheInvalidationRelay : IPublicationObserver, IDisposable
{
    private readonly CacheInvalidator _local;
    private readonly ICacheInvalidationBus _bus;
    private readonly IDisposable _subscription;

    /// <param name="local">This process's invalidator.</param>
    /// <param name="bus">The bus every instance shares.</param>
    /// <param name="origin">This instance's id on the bus; a new GUID when <see langword="null"/>.</param>
    public CacheInvalidationRelay(CacheInvalidator local, ICacheInvalidationBus bus, string? origin = null)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(bus);
        _local = local;
        _bus = bus;
        Origin = string.IsNullOrWhiteSpace(origin) ? Guid.NewGuid().ToString("N") : origin;
        _subscription = bus.Subscribe(OnMessageAsync);
    }

    /// <summary>This instance's id on the bus.</summary>
    public string Origin { get; }

    /// <inheritdoc />
    public async ValueTask OnPublishedAsync(DocumentPublished change, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        await _local.OnPublishedAsync(change, cancellationToken).ConfigureAwait(false);
        await _bus.PublishAsync(CacheInvalidationMessage.ForPublication(change, Origin), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The active generation moved: evict every tracked entry here and in every other instance.</summary>
    public async ValueTask OnGenerationActivatedAsync(string generationId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(generationId);
        var message = CacheInvalidationMessage.ForGeneration(generationId, Origin);
        await _local.ApplyAsync(message, cancellationToken).ConfigureAwait(false);
        await _bus.PublishAsync(message, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose() => _subscription.Dispose();

    private ValueTask OnMessageAsync(CacheInvalidationMessage message, CancellationToken cancellationToken) =>
        string.Equals(message.Origin, Origin, StringComparison.Ordinal)
            ? ValueTask.CompletedTask   // evicted locally before it was sent
            : new ValueTask(_local.ApplyAsync(message, cancellationToken));
}

/// <summary>
/// The publishing half alone, for a process that holds no cache (the reindex job): it
/// broadcasts every publication it observes and every generation move it is told about.
/// </summary>
public sealed class CacheInvalidationPublisher : IPublicationObserver
{
    private readonly ICacheInvalidationBus _bus;

    /// <param name="bus">The bus the API instances listen on.</param>
    /// <param name="origin">This process's id on the bus; a new GUID when <see langword="null"/>.</param>
    public CacheInvalidationPublisher(ICacheInvalidationBus bus, string? origin = null)
    {
        ArgumentNullException.ThrowIfNull(bus);
        _bus = bus;
        Origin = string.IsNullOrWhiteSpace(origin) ? "publisher-" + Guid.NewGuid().ToString("N") : origin;
    }

    /// <summary>This process's id on the bus.</summary>
    public string Origin { get; }

    /// <inheritdoc />
    public ValueTask OnPublishedAsync(DocumentPublished change, CancellationToken cancellationToken = default) =>
        _bus.PublishAsync(CacheInvalidationMessage.ForPublication(change, Origin), cancellationToken);

    /// <summary>Broadcast that <paramref name="generationId"/> is now the active generation.</summary>
    public ValueTask OnGenerationActivatedAsync(string generationId, CancellationToken cancellationToken = default) =>
        _bus.PublishAsync(CacheInvalidationMessage.ForGeneration(generationId, Origin), cancellationToken);
}
