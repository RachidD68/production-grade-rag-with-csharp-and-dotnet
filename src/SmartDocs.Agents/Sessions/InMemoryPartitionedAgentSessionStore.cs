using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.Agents.AI;

namespace SmartDocs.Agents.Sessions;

/// <summary>
/// An in-memory <see cref="AgentSessionStore"/> that honours every partition of the key
/// and stores the serialized session (<see cref="AIAgent.SerializeSessionAsync"/>), so
/// each lookup returns an independent instance. It can count and erase all sessions of
/// one subject, for GDPR erasure.
/// </summary>
/// <remarks>
/// Experimental because <see cref="AgentSessionStore"/> and <see cref="AgentSessionStoreKey"/>
/// are <c>[Experimental("MAAI001")]</c>. MAF's own in-memory store ships only in the
/// preview hosting package, which SmartDocs does not use.
/// </remarks>
[Experimental("MAAI001")]
public sealed class InMemoryPartitionedAgentSessionStore : AgentSessionStore
{
    private readonly ConcurrentDictionary<AgentSessionStoreKey, JsonElement> _sessions = new();

    /// <inheritdoc />
    public override async ValueTask SaveSessionAsync(
        AIAgent agent,
        AgentSessionStoreKey key,
        AgentSession session,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(session);
        var json = await agent.SerializeSessionAsync(session, cancellationToken: cancellationToken).ConfigureAwait(false);
        _sessions[key] = json.Clone();
    }

    /// <inheritdoc />
    public override async ValueTask<AgentSession?> GetSessionAsync(
        AIAgent agent,
        AgentSessionStoreKey key,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(key);
        return _sessions.TryGetValue(key, out var json)
            ? await agent.DeserializeSessionAsync(json, cancellationToken: cancellationToken).ConfigureAwait(false)
            : null;
    }

    /// <inheritdoc />
    /// <remarks>Deleting a missing session is a no-op.</remarks>
    public override ValueTask DeleteSessionAsync(
        AIAgent agent,
        AgentSessionStoreKey key,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        _sessions.TryRemove(key, out _);
        return ValueTask.CompletedTask;
    }

    /// <summary>How many sessions are stored for (<paramref name="tenantId"/>, <paramref name="subjectId"/>): erasure verification.</summary>
    public int CountFor(string tenantId, string subjectId) =>
        _sessions.Keys.Count(key => BelongsTo(key, tenantId, subjectId));

    /// <summary>Deletes every session of (<paramref name="tenantId"/>, <paramref name="subjectId"/>) and returns how many were deleted.</summary>
    public Task<int> DeleteAllForSubjectAsync(string tenantId, string subjectId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(tenantId);
        ArgumentException.ThrowIfNullOrEmpty(subjectId);
        var deleted = 0;
        foreach (var key in _sessions.Keys.Where(key => BelongsTo(key, tenantId, subjectId)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_sessions.TryRemove(key, out _))
            {
                deleted++;
            }
        }
        return Task.FromResult(deleted);
    }

    private static bool BelongsTo(AgentSessionStoreKey key, string tenantId, string subjectId) =>
        key.Partitions is { } partitions &&
        partitions.TryGetValue(SmartDocsSessionKeys.TenantPartition, out var tenant) &&
        partitions.TryGetValue(SmartDocsSessionKeys.SubjectPartition, out var subject) &&
        string.Equals(tenant, tenantId, StringComparison.Ordinal) &&
        string.Equals(subject, subjectId, StringComparison.Ordinal);
}
