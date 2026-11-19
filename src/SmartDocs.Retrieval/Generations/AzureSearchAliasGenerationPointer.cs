using Azure;
using Azure.Search.Documents.Indexes;
using Azure.Search.Documents.Indexes.Models;
using SmartDocs.Core.Generations;

namespace SmartDocs.Retrieval.Generations;

/// <summary>
/// The active-generation pointer as an Azure AI Search alias. The alias names the
/// physical index of the published generation, <c>{alias}-{generationId}</c> (the
/// service form of the registry's <c>{alias}__{generationId}</c>, see
/// <see cref="AzureSearchGenerationIndexProvisioner.ServiceIndexName"/>), and
/// <see cref="ActiveGeneration.Revision"/> is the alias ETag.
/// </summary>
/// <remarks>
/// <para>
/// This is a true compare-and-swap. A move sends the alias back with
/// <c>If-Match: &lt;expected ETag&gt;</c>, so a concurrent writer that moved the
/// alias first makes the service answer 412, which is reported as
/// <see langword="false"/>. Setting the pointer for the first time creates the
/// alias, and a 409 (someone else created it first) is reported as
/// <see langword="false"/> too.
/// </para>
/// <para>
/// Azure.Search.Documents 12.0.0 lists a
/// <c>CreateOrUpdateAliasAsync(string, SearchAlias, MatchConditions, CancellationToken)</c>
/// overload in its XML docs, but it is not public: a call to it does not compile
/// (CS1501, no overload takes 4 arguments). <see cref="SearchAlias.ETag"/> can only
/// be set by the service. The
/// swap therefore re-reads the alias, refuses at once if its ETag is not the
/// expected one, and sends that same alias object back with
/// <c>onlyIfUnchanged: true</c>: its ETag is the expected one, so the If-Match
/// header is exactly the expected revision.
/// </para>
/// <para>
/// <see cref="ActiveGeneration.PhysicalIndexName"/> from this pointer is the
/// service name (<c>{alias}-{id}</c>), while the registry's
/// <see cref="IndexGeneration.PhysicalIndexName"/> keeps the registry form
/// (<c>{alias}__{id}</c>). Code that matches the pointer against the registry must
/// compare <see cref="ActiveGeneration.GenerationId"/>, or map the registry name
/// through <see cref="AzureSearchGenerationIndexProvisioner.ServiceIndexName"/>
/// first; the two physical names are never equal.
/// </para>
/// <para>
/// Readers resolve the alias once, at request start, and then query the physical
/// index directly; nothing opens the alias name as an index.
/// </para>
/// </remarks>
public sealed class AzureSearchAliasGenerationPointer : IActiveGenerationPointer
{
    private readonly SearchIndexClient _indexClient;

    /// <param name="indexClient">The index client of the search service.</param>
    /// <param name="aliasName">The alias readers resolve, e.g. <c>smartdocs</c>.</param>
    public AzureSearchAliasGenerationPointer(SearchIndexClient indexClient, string aliasName)
    {
        ArgumentNullException.ThrowIfNull(indexClient);
        ArgumentException.ThrowIfNullOrWhiteSpace(aliasName);
        _indexClient = indexClient;
        AliasName = aliasName;
    }

    /// <summary>The alias this pointer moves.</summary>
    public string AliasName { get; }

    /// <inheritdoc />
    public string Kind => "azure-search-alias";

    /// <inheritdoc />
    public async ValueTask<ActiveGeneration?> ReadAsync(CancellationToken cancellationToken = default)
    {
        var alias = await GetAliasOrNullAsync(cancellationToken).ConfigureAwait(false);
        return alias is null ? null : ToActive(alias);
    }

    /// <inheritdoc />
    public async ValueTask<bool> TryCompareAndSwapAsync(
        ActiveGeneration? expected,
        IndexGeneration next,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(next);
        var physical = AzureSearchGenerationIndexProvisioner.ServiceIndexName(next.PhysicalIndexName);

        if (expected is null)
        {
            try
            {
                await _indexClient
                    .CreateAliasAsync(new SearchAlias(AliasName, physical), cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }
            catch (RequestFailedException ex) when (ex.Status == 409)
            {
                return false;
            }
        }

        var current = await GetAliasOrNullAsync(cancellationToken).ConfigureAwait(false);
        if (current is null || RevisionOf(current) != expected.Value.Revision)
        {
            return false;
        }

        current.Indexes.Clear();
        current.Indexes.Add(physical);
        try
        {
            await _indexClient
                .CreateOrUpdateAliasAsync(current, onlyIfUnchanged: true, cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status is 412 or 404)
        {
            return false;
        }
    }

    /// <summary>
    /// The generation id of a physical index name: the part after <c>{alias}-</c>
    /// (or the registry form <c>{alias}__</c>). An alias that points at an index outside that naming
    /// scheme (one made by hand before generations existed) reports the index name
    /// itself as the id.
    /// </summary>
    internal static string GenerationIdOf(string aliasName, string physicalIndexName)
    {
        foreach (var separator in (ReadOnlySpan<string>)["__", "-"])
        {
            var prefix = aliasName + separator;
            if (physicalIndexName.StartsWith(prefix, StringComparison.Ordinal) && physicalIndexName.Length > prefix.Length)
            {
                return physicalIndexName[prefix.Length..];
            }
        }
        return physicalIndexName;
    }

    private ActiveGeneration ToActive(SearchAlias alias)
    {
        var physical = alias.Indexes.Count == 1
            ? alias.Indexes[0]
            : throw new InvalidOperationException(
                $"Alias '{AliasName}' maps {alias.Indexes.Count} indexes; a generation pointer maps exactly one.");
        return new ActiveGeneration(GenerationIdOf(AliasName, physical), physical, RevisionOf(alias));
    }

    private static string RevisionOf(SearchAlias alias) => alias.ETag?.ToString() ?? string.Empty;

    private async Task<SearchAlias?> GetAliasOrNullAsync(CancellationToken cancellationToken)
    {
        try
        {
            var response = await _indexClient.GetAliasAsync(AliasName, cancellationToken).ConfigureAwait(false);
            return response.Value;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }
}
