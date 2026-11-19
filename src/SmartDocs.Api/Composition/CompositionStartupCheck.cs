using SmartDocs.Core.Abstractions;
using SmartDocs.Reranking;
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
/// The check sees the outermost type of each registration; a decorator a host adds around
/// an unwrapped retriever hides it. Register such retrievers with
/// <c>AddSmartDocsAuthorizingRetriever</c>.
/// </para>
/// </remarks>
internal sealed class CompositionStartupCheck(IServiceProvider services, CompositionReportHolder holder) : IStartupFilter
{
    private static readonly Type[] ComposedRetrievers =
        [typeof(DenseRetriever), typeof(RerankingMiddleware), typeof(Performance.RetrievalCache), typeof(AuthorizingRetriever)];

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
                var type = retriever.GetType();
                checks.Add(ComposedRetrievers.Contains(type)
                    ? new("retriever", true, $"{type.Name} ({retriever.Strategy}).")
                    : new("retriever", false,
                        $"{type.Name} ({retriever.Strategy}) is not wrapped: its results would skip the VectorSearch exit check. " +
                        "Register it with AddSmartDocsAuthorizingRetriever."));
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
