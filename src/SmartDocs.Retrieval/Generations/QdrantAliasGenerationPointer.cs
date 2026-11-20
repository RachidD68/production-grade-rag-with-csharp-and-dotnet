using Grpc.Core;
using Qdrant.Client;
using Qdrant.Client.Grpc;
using SmartDocs.Core.Generations;

namespace SmartDocs.Retrieval.Generations;

/// <summary>
/// The active-generation pointer as a Qdrant collection alias: the alias
/// (for example <c>smartdocs</c>) names the physical collection of the published
/// generation (<c>smartdocs__g-20261119-001</c>).
/// </summary>
/// <remarks>
/// <para>
/// <see cref="ReadAsync"/> lists the aliases, finds this one and maps its target
/// <c>{alias}__{id}</c> back to the generation id. <see cref="ActiveGeneration.Revision"/>
/// is the target collection name. A target that does not follow the
/// <c>{alias}__{id}</c> pattern (a collection adopted from before generations) reads
/// with the collection name as its generation id.
/// </para>
/// <para>
/// <b>Qdrant has no compare-and-swap on aliases.</b> <see cref="TryCompareAndSwapAsync"/>
/// re-reads the alias and returns <see langword="false"/> when it no longer names
/// <c>expected</c>; otherwise it sends one <c>UpdateAliases</c> request holding
/// <c>[DeleteAlias, CreateAlias]</c>, which Qdrant applies atomically, so a reader
/// never sees the alias missing. A second writer that moves the alias between the
/// re-read and the update is <em>not</em> excluded here: it is excluded only by the
/// registry revision CAS that <c>IndexGenerationLifecycle</c> takes before it moves
/// the pointer. The reconcile itself is idempotent. Qdrant 1.19 applies a
/// <c>CreateAlias</c> over an existing alias and a <c>DeleteAlias</c> of a missing one
/// without an error, so it never reports that race; a server that does reject it with
/// <c>NotFound</c> or <c>AlreadyExists</c> makes the swap return <see langword="false"/>
/// instead of throwing.
/// </para>
/// </remarks>
public sealed class QdrantAliasGenerationPointer : IActiveGenerationPointer
{
    private readonly QdrantClient _client;

    /// <param name="client">An initialized Qdrant gRPC client.</param>
    /// <param name="aliasName">The alias readers' physical names derive from (the registry's alias).</param>
    public QdrantAliasGenerationPointer(QdrantClient client, string aliasName)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(aliasName);
        _client = client;
        AliasName = aliasName;
    }

    /// <summary>The Qdrant alias this pointer moves.</summary>
    public string AliasName { get; }

    /// <inheritdoc />
    public string Kind => "qdrant-alias";

    /// <inheritdoc />
    public async ValueTask<ActiveGeneration?> ReadAsync(CancellationToken cancellationToken = default)
    {
        var aliases = await _client.ListAliasesAsync(cancellationToken).ConfigureAwait(false);
        var target = aliases.FirstOrDefault(a => string.Equals(a.AliasName, AliasName, StringComparison.Ordinal))?.CollectionName;
        if (target is null)
        {
            return null;
        }
        var prefix = AliasName + "__";
        var generationId = target.StartsWith(prefix, StringComparison.Ordinal) && target.Length > prefix.Length
            ? target[prefix.Length..]
            : target;
        return new ActiveGeneration(generationId, target, target);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException">
    /// <paramref name="next"/>'s physical index is not <c>{alias}__{id}</c>, so the
    /// alias could not be read back to its generation.
    /// </exception>
    public async ValueTask<bool> TryCompareAndSwapAsync(ActiveGeneration? expected, IndexGeneration next, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(next);
        var physical = $"{AliasName}__{next.Id}";
        if (!string.Equals(next.PhysicalIndexName, physical, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Generation '{next.Id}' has physical index '{next.PhysicalIndexName}'; alias '{AliasName}' can only point at '{physical}'.",
                nameof(next));
        }

        var current = await ReadAsync(cancellationToken).ConfigureAwait(false);
        if (current != expected)
        {
            return false;
        }

        // One UpdateAliases request: Qdrant applies its actions atomically.
        var operations = new List<AliasOperations>(2);
        if (current is not null)
        {
            operations.Add(new AliasOperations { DeleteAlias = new DeleteAlias { AliasName = AliasName } });
        }
        operations.Add(new AliasOperations
        {
            CreateAlias = new CreateAlias { AliasName = AliasName, CollectionName = next.PhysicalIndexName },
        });
        try
        {
            await _client.UpdateAliasesAsync(operations, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (RpcException ex) when (ex.StatusCode is StatusCode.NotFound or StatusCode.AlreadyExists)
        {
            // Another writer moved the alias after the re-read: the delete found no alias,
            // or the create found one already there. Either way this swap lost.
            return false;
        }
        return true;
    }
}
