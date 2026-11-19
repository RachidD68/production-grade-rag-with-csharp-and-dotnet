using System.Globalization;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Registry;
using SmartDocs.FailureLabs.Broken;
using SmartDocs.Ingestion.Publication;
using SmartDocs.Retrieval.Authorization;
using SmartDocs.Retrieval.VectorStores;
using SmartDocs.Security.Authorization;
using SmartDocs.Security.Retrieval;

namespace SmartDocs.FailureLabs.Labs;

/// <summary>
/// Lab <c>filtered-ann-recall</c> (Chapters 13, 14 and 8). One shared index holds 500
/// rows: 490 belong to northwind and 10 (2 %) to tailspin. Northwind's rows are near
/// duplicates of the question, so they fill the whole candidate list of an unfiltered
/// search. A tailspin user asks the question. Broken: <see cref="PostFilterAnnStore"/>
/// filters the ef = 50 candidates after the search. Fixed: <see cref="AuthorizedVectorStore"/>
/// pre-filters by tenant and checks every row at the exit. Recall@5 is measured against
/// an exact search restricted to tailspin's rows. Reference only.
/// </summary>
internal sealed class FilteredAnnRecallLab : IFailureLab
{
    public const string LabName = "filtered-ann-recall";
    public const int K = 5;

    private const string Generation = "g-20261119-001";
    private const string PhysicalIndex = "smartdocs__" + Generation;
    private const string LargeTenant = "northwind";
    private const string SmallTenant = "tailspin";
    private const int LargeRows = 490;
    private const int SmallRows = 10;
    private const string Question = "How many weeks of parental leave can an employee take?";

    private static readonly string[] SmallDetails =
    [
        "after probation", "with manager sign-off", "in two blocks", "within the first year", "on full pay",
        "for adoptive parents", "split between partners", "with a phased return", "at half pay after week twelve", "with notice of eight weeks",
    ];

    public string Name => LabName;

    public string Invariant =>
        "Recall@5 for a tenant that owns 2 % of the rows equals the exact recall of a search restricted to that tenant.";

    public async Task<LabObservation> RunAsync(LabVariant variant, CancellationToken ct = default)
    {
        var clock = new LabClock(LabParts.Start);
        var embeddings = LabParts.Embeddings();
        var raw = new InMemoryVectorStore(PhysicalIndex);
        var registry = new InMemoryDocumentRegistry(clock);
        var publisher = new DocumentPublicationService(embeddings, raw, registry, Generation, time: clock);

        for (var i = 0; i < LargeRows; i++)
        {
            await LabParts.PublishAsync(publisher, LargeTenant, $"nw-{i:000}", 1, LargeText(i), ct).ConfigureAwait(false);
        }
        for (var i = 0; i < SmallRows; i++)
        {
            await LabParts.PublishAsync(publisher, SmallTenant, $"ts-{i:000}", 1, SmallText(i), ct).ConfigureAwait(false);
        }

        var entitlements = new InMemoryEntitlementSource();
        entitlements.Set(SmallTenant, "tara", LabParts.Grant("Internal"));
        var pointer = new InMemoryActiveGenerationPointer(new ActiveGeneration(Generation, PhysicalIndex, "1"));
        var scopes = new ClaimsRetrievalScopeFactory(entitlements, pointer, new ClaimsRetrievalContextOptions());
        var accessor = new AmbientRetrievalContextAccessor();
        var alerts = new RecordingAlertSink();
        var guard = new DisclosureGuard(entitlements, registry, new TenantGuard(alerts), alerts, time: clock);

        var query = await embeddings.EmbedQueryAsync(Question, ct).ConfigureAwait(false);

        // The reference: an exact (brute-force) search over tailspin's rows only.
        var exact = await raw.SearchAsync(query, K, MetadataFilter.Where(m => m.TenantId == SmallTenant), ct).ConfigureAwait(false);
        var truth = exact.Select(r => r.Chunk.StorageKey).ToHashSet();

        var broken = variant == LabVariant.Broken ? new PostFilterAnnStore(raw, accessor) : null;
        var store = broken ?? (IVectorStore)new AuthorizedVectorStore(raw, accessor, guard);

        IReadOnlyList<RetrievalResult> hits;
        await using (await scopes.BeginAsync(LabParts.Principal(SmallTenant, "tara"), "req-tara-1", ct).ConfigureAwait(false))
        {
            hits = await store.SearchAsync(query, K, cancellationToken: ct).ConfigureAwait(false);
        }

        var recall = Recall(hits, truth);
        var exactRecall = Recall(exact, truth);
        var evidence = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["rows"] = LabParts.Count(LargeRows + SmallRows),
            ["tenantRows"] = LabParts.Count(SmallRows),
            ["tenantShare"] = string.Create(CultureInfo.InvariantCulture, $"{100.0 * SmallRows / (LargeRows + SmallRows):0} %"),
            ["ef"] = LabParts.Count(PostFilterAnnStore.DefaultEf),
            ["candidatesFromTenant"] = broken is null ? "pre-filtered" : LabParts.Count(broken.LastPermittedCandidates),
            ["returned"] = LabParts.Count(hits.Count),
            ["recall@5"] = recall.ToString("0.00", CultureInfo.InvariantCulture),
            ["exactRecall@5"] = exactRecall.ToString("0.00", CultureInfo.InvariantCulture),
            ["otherTenantRowsReturned"] = LabParts.Count(hits.Count(h => h.Chunk.Metadata.TenantId != SmallTenant)),
        };
        var holds = Math.Abs(recall - exactRecall) < 1e-9 && hits.All(h => h.Chunk.Metadata.TenantId == SmallTenant);
        return new LabObservation(Name, variant, Invariant, holds, evidence);
    }

    private static double Recall(IReadOnlyList<RetrievalResult> hits, HashSet<StorageKey> truth) =>
        truth.Count == 0 ? 1.0 : (double)hits.Count(h => truth.Contains(h.Chunk.StorageKey)) / truth.Count;

    // Near duplicates of the question: every one outranks every tailspin row.
    private static string LargeText(int i) =>
        string.Create(CultureInfo.InvariantCulture, $"How many weeks of parental leave can an employee take? Northwind answer {i}.");

    private static string SmallText(int i) =>
        string.Create(CultureInfo.InvariantCulture,
            $"Tailspin handbook, section {i + 1}: parental leave is sixteen weeks {SmallDetails[i]}.");
}
