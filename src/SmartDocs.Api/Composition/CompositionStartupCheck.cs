using SmartDocs.Core.Abstractions;
using SmartDocs.Reranking;
using SmartDocs.Reranking.Authorization;
using SmartDocs.Retrieval;
using SmartDocs.Retrieval.Authorization;
using SmartDocs.Security.Abstractions;

namespace SmartDocs.Api.Composition;

/// <summary>Holds the composition's report: the configuration checks, then the service checks at startup.</summary>
internal sealed class CompositionReportHolder(CompositionReport report)
{
    public CompositionReport Report { get; set; } = report;

    /// <summary>True once the service checks have run (they run once per host).</summary>
    public bool ServicesVerified { get; set; }
}

/// <summary>
/// The service half of the composition check, run once the container is built (so it also
/// sees a registration a test or a later <c>AddSingleton</c> made after the composition):
/// the reader <see cref="IVectorStore"/> must still be the <see cref="AuthorizedVectorStore"/>,
/// and every <see cref="IRetriever"/> must be one the composition built over it or an
/// <see cref="AuthorizingRetriever"/>. A hybrid, graph or self-query retriever registered
/// on its own would query an index of its own and skip the exit check, so it is refused.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="NamedCompositionExtensions.MapCompositionReport"/> runs the check as soon as the
/// app is built, so a refused composition fails in <c>Program.cs</c> before the host starts;
/// the startup filter runs it for a host that maps no report. It runs once.
/// </para>
/// <para>
/// The check walks each registration's decorator chain: a known decorator
/// (<see cref="RerankingMiddleware"/>, <see cref="Performance.RetrievalCache"/>, both
/// <see cref="IDecoratingRetriever"/>s) is followed through <see cref="IDecoratingRetriever.Inner"/>
/// to the retriever that queries an index, which must be a <see cref="DenseRetriever"/> or an
/// <see cref="AuthorizingRetriever"/>. Any other type, at any depth, is refused. Register such
/// retrievers with <c>AddSmartDocsAuthorizingRetriever</c>.
/// </para>
/// </remarks>
internal sealed class CompositionStartupCheck(IServiceProvider services, CompositionReportHolder holder) : IStartupFilter
{
    /// <summary>The retrievers that may answer a query: over the authorized store, or wrapped.</summary>
    private static readonly Type[] AuthorizedRetrievers = [typeof(DenseRetriever), typeof(AuthorizingRetriever)];

    /// <summary>The decorators the composition builds; the check walks through them.</summary>
    private static readonly Type[] ComposedDecorators = [typeof(RerankingMiddleware), typeof(Performance.RetrievalCache)];

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        Verify(services, holder);
        return next;
    }

    /// <summary>Run the service checks once; throw <see cref="CompositionValidationException"/> when one fails.</summary>
    public static void Verify(IServiceProvider services, CompositionReportHolder holder)
    {
        lock (holder)
        {
            if (holder.ServicesVerified)
            {
                return;
            }
            holder.ServicesVerified = true;
        }

        var checks = new List<CompositionCheck>();

        var store = services.GetRequiredService<IVectorStore>();
        checks.Add(store is AuthorizedVectorStore
            ? new("vector-store", true, "The reader store is the AuthorizedVectorStore over the pinned generation.")
            : new("vector-store", false,
                $"The registered IVectorStore is {store.GetType().Name}, not the AuthorizedVectorStore: a registration after the composition replaced it."));

        using (var scope = services.CreateScope())
        {
            foreach (var retriever in scope.ServiceProvider.GetServices<IRetriever>())
            {
                checks.AddRange(CheckChain(retriever));
            }
        }

        _ = services.GetRequiredService<ISecurityAlertSink>();
        var report = holder.Report with { Checks = [.. holder.Report.Checks, .. checks] };
        holder.Report = report;
        if (!report.IsValid)
        {
            throw new CompositionValidationException(report);
        }
    }

    /// <summary>
    /// Walk the known decorators down to the retriever that queries an index, and check it.
    /// Each <see cref="RerankingMiddleware"/> on the way adds a <c>reranker</c> check: a hosted
    /// reranker (<see cref="IExternalReranker"/>) must sit behind an <see cref="AuthorizingReranker"/>.
    /// </summary>
    private static IEnumerable<CompositionCheck> CheckChain(IRetriever retriever)
    {
        var chain = new List<string>();
        var current = retriever;
        while (current is IDecoratingRetriever decorator && ComposedDecorators.Contains(current.GetType()))
        {
            chain.Add(current.GetType().Name);
            if (current is RerankingMiddleware middleware)
            {
                yield return CheckReranker(middleware.Reranker);
            }
            current = decorator.Inner;
        }
        chain.Add(current.GetType().Name);
        var path = string.Join(" -> ", chain);
        yield return AuthorizedRetrievers.Contains(current.GetType())
            ? new("retriever", true, $"{path} ({retriever.Strategy}).")
            : new("retriever", false,
                $"{path} ({retriever.Strategy}): {current.GetType().Name} is not wrapped, so its results would skip the VectorSearch exit check. " +
                "Register it with AddSmartDocsAuthorizingRetriever.");
    }

    private static CompositionCheck CheckReranker(IReranker reranker) => reranker switch
    {
        AuthorizingReranker guarded => new("reranker", true,
            $"{guarded.Implementation}: the candidates cross the ExternalReranker boundary first."),
        IExternalReranker hosted => new("reranker", false,
            $"{hosted.Implementation} sends candidate text out of the process without an IDisclosureGuard: " +
            "compose it with AddSmartDocsReranking, which wraps it in an AuthorizingReranker."),
        _ => new("reranker", true, $"{reranker.Implementation}: in process, over the authorized candidates."),
    };
}

/// <summary>Writes every security incident (<c>tenant-leak-prevented</c>, ...) to the log, never chunk text.</summary>
internal sealed partial class LoggingSecurityAlertSink(ILogger<LoggingSecurityAlertSink> logger) : ISecurityAlertSink
{
    public Task RaiseAsync(SecurityIncident incident, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(incident);
        Log.Incident(logger, incident.Kind, incident.Detail);
        return Task.CompletedTask;
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Security incident {Kind}: {Detail}")]
        public static partial void Incident(ILogger logger, string kind, string detail);
    }
}
