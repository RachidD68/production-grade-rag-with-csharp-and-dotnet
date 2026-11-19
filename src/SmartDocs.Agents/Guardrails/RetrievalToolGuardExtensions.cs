using System.Diagnostics.Metrics;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SmartDocs.Core.Authorization;

namespace SmartDocs.Agents.Guardrails;

/// <summary>Reference: which tool names the retrieval tool guard treats as retrieval tools.</summary>
public sealed record RetrievalToolGuardOptions
{
    /// <summary>The retrieval tools; by default <see cref="SmartDocsAgentTools.RetrievalToolNames"/>.</summary>
    public IReadOnlySet<string> RetrievalToolNames { get; init; } = SmartDocsAgentTools.RetrievalToolNames;
}

/// <summary>One audited agent tool call at the <see cref="DisclosureBoundary.AgentTool"/> boundary.</summary>
/// <param name="ToolName">The tool the model asked for.</param>
/// <param name="RequestId">The request of the context, or <see langword="null"/> when there was none.</param>
/// <param name="TenantId">The tenant of the context, or <see langword="null"/>.</param>
/// <param name="IndexGeneration">The pinned generation of the context, or <see langword="null"/>.</param>
/// <param name="Allowed"><see langword="false"/> when the call was refused for lack of a context.</param>
/// <param name="AtUtc">When the decision was taken.</param>
public sealed record AgentToolAuditRecord(
    string ToolName,
    string? RequestId,
    string? TenantId,
    string? IndexGeneration,
    bool Allowed,
    DateTimeOffset AtUtc);

/// <summary>
/// MAF function middleware that guards the retrieval tools of an agent: a call runs only
/// under an authorized <see cref="RetrievalContext"/>, and every call is audited.
/// </summary>
/// <remarks>
/// <para>
/// For a call whose function name is a retrieval tool, the middleware takes the ambient
/// context, or else the one carried on the run's options
/// (<see cref="RetrievalContextRunOptions"/> via <see cref="AIAgent.CurrentRunContext"/>).
/// Without one it audits <c>agent-tool-denied</c> and returns
/// <see cref="RefusalMessage"/>; the tool body is not called. With one it begins the
/// ambient scope (a no-op when the context is already ambient), calls the tool and
/// audits the tool, request id and generation.
/// </para>
/// <para>
/// The middleware never inspects the tool result. <c>AIFunctionFactory</c> marshals return
/// values to <c>JsonElement</c> by default (<c>AIFunctionFactoryOptions.MarshalResult</c>),
/// so a type test on the result would never match. Authorization happens inside the
/// tool: its retriever reads through <c>AuthorizedVectorStore</c> under the ambient context.
/// </para>
/// <para>
/// Limits. The middleware runs only for functions the agent invokes through MAF's
/// function-invocation pipeline (a <see cref="ChatClientAgent"/> over a chat client with
/// function invocation, the default), and only for functions in <c>ChatOptions.Tools</c>.
/// Functions placed in <c>FunctionInvokingChatClient.AdditionalTools</c> are not covered,
/// so SmartDocs never registers a retrieval tool there.
/// </para>
/// <para>
/// Audit. This project references neither Security nor its <c>IAuditSink</c>; the guard logs
/// through <see cref="ILogger"/>, increments <c>smartdocs.authz.agent_tool{tool, outcome}</c>
/// and calls the optional <c>audit</c> callback, which hosts forward to <c>IAuditSink</c>.
/// </para>
/// </remarks>
public static partial class RetrievalToolGuardExtensions
{
    /// <summary>The string a refused retrieval tool call returns to the model.</summary>
    public const string RefusalMessage = "retrieval unavailable: no authorized context";

    /// <summary>The meter the guard counts on.</summary>
    public const string MeterName = "SmartDocs.Agents";

    /// <summary>The counter of guarded calls, tagged <c>tool</c> and <c>outcome</c> (<c>allowed</c> / <c>denied</c>).</summary>
    public const string CounterName = "smartdocs.authz.agent_tool";

    private static readonly Meter GuardMeter = new(MeterName);
    private static readonly Counter<long> Calls = GuardMeter.CreateCounter<long>(CounterName, unit: "{call}");

    /// <summary>Adds the retrieval tool guard to the agent pipeline.</summary>
    /// <param name="builder">The agent builder.</param>
    /// <param name="audit">Optional audit callback, called once per guarded call.</param>
    /// <param name="loggerFactory">Optional logger factory.</param>
    /// <param name="options">Which tools are retrieval tools.</param>
    public static AIAgentBuilder UseRetrievalToolGuard(
        this AIAgentBuilder builder,
        Func<AgentToolAuditRecord, CancellationToken, ValueTask>? audit = null,
        ILoggerFactory? loggerFactory = null,
        RetrievalToolGuardOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var toolNames = (options ?? new RetrievalToolGuardOptions()).RetrievalToolNames;
        var logger = (loggerFactory ?? NullLoggerFactory.Instance).CreateLogger(typeof(RetrievalToolGuardExtensions).FullName!);
        var clock = TimeProvider.System;

        return builder.Use(async (agent, invocation, next, cancellationToken) =>
        {
            var toolName = invocation.Function.Name;
            if (!toolNames.Contains(toolName))
            {
                return await next(invocation, cancellationToken).ConfigureAwait(false);
            }

            var context = AgentRetrievalContext.Current();
            if (context is null)
            {
                LogDenied(logger, toolName, agent.Name);
                Calls.Add(1, new KeyValuePair<string, object?>("tool", toolName), new KeyValuePair<string, object?>("outcome", "denied"));
                await AuditAsync(audit, new AgentToolAuditRecord(toolName, null, null, null, Allowed: false, clock.GetUtcNow()), cancellationToken).ConfigureAwait(false);
                return RefusalMessage;
            }

            using var scope = AmbientRetrievalContextAccessor.Begin(context);
            try
            {
                return await next(invocation, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                LogAllowed(logger, toolName, context.RequestId, context.TenantId, context.IndexGeneration);
                Calls.Add(1, new KeyValuePair<string, object?>("tool", toolName), new KeyValuePair<string, object?>("outcome", "allowed"));
                await AuditAsync(
                    audit,
                    new AgentToolAuditRecord(toolName, context.RequestId, context.TenantId, context.IndexGeneration, Allowed: true, clock.GetUtcNow()),
                    cancellationToken).ConfigureAwait(false);
            }
        });
    }

    private static ValueTask AuditAsync(
        Func<AgentToolAuditRecord, CancellationToken, ValueTask>? audit,
        AgentToolAuditRecord record,
        CancellationToken cancellationToken) =>
        audit is null ? ValueTask.CompletedTask : audit(record, cancellationToken);

    [LoggerMessage(EventId = 2201, EventName = "agent-tool-denied", Level = LogLevel.Warning,
        Message = "agent-tool-denied: tool {ToolName} of agent {AgentName} was called without an authorized RetrievalContext")]
    private static partial void LogDenied(ILogger logger, string toolName, string? agentName);

    [LoggerMessage(EventId = 2202, EventName = "agent-tool-allowed", Level = LogLevel.Information,
        Message = "agent-tool-allowed: tool {ToolName} for request {RequestId}, tenant {TenantId}, generation {IndexGeneration}")]
    private static partial void LogAllowed(ILogger logger, string toolName, string requestId, string tenantId, string indexGeneration);
}
