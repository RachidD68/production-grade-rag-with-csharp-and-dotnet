using System.Diagnostics.CodeAnalysis;
using Microsoft.Agents.AI;
using SmartDocs.Core.Authorization;

namespace SmartDocs.Agents.Sessions;

/// <summary>Builds the partitioned store key of a caller's agent session.</summary>
/// <remarks>
/// Experimental because <see cref="AgentSessionStoreKey"/> is <c>[Experimental("MAAI001")]</c>.
/// </remarks>
[Experimental("MAAI001")]
public static class SmartDocsSessionKeys
{
    /// <summary>The partition that holds the tenant id.</summary>
    public const string TenantPartition = "tenant";

    /// <summary>The partition that holds the subject id.</summary>
    public const string SubjectPartition = "subject";

    /// <summary>
    /// The key of <paramref name="sessionId"/> for the caller of <paramref name="context"/>:
    /// the session id, partitioned by tenant and subject. The same session id under another
    /// tenant or subject is a different key, so it can never load this session.
    /// </summary>
    public static AgentSessionStoreKey For(RetrievalContext context, string sessionId)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return new AgentSessionStoreKey(sessionId)
            .WithPartition(TenantPartition, context.TenantId)
            .WithPartition(SubjectPartition, context.SubjectId);
    }
}
