using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.Agents.AI;
using SmartDocs.Core.Hashing;

namespace SmartDocs.Agents.Sessions;

/// <summary>
/// Reference: a durable <see cref="AgentSessionStore"/> with one JSON file per key, named by
/// the digest of the session id and every partition. Delete is <see cref="File.Delete"/>.
/// </summary>
/// <remarks>
/// Experimental because <see cref="AgentSessionStore"/> is <c>[Experimental("MAAI001")]</c>.
/// Writes go to a temporary file that is then moved over the target, so a reader never
/// sees a half-written session. One process writes a key at a time; there is no lock.
/// </remarks>
/// <param name="directory">The folder that holds the session files; created when missing.</param>
[Experimental("MAAI001")]
public sealed class FileAgentSessionStore(string directory) : AgentSessionStore
{
    private readonly string _directory = Directory.CreateDirectory(
        string.IsNullOrWhiteSpace(directory) ? throw new ArgumentException("A directory is required.", nameof(directory)) : directory).FullName;

    /// <inheritdoc />
    public override async ValueTask SaveSessionAsync(
        AIAgent agent,
        AgentSessionStoreKey key,
        AgentSession session,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(session);
        var json = await agent.SerializeSessionAsync(session, cancellationToken: cancellationToken).ConfigureAwait(false);
        var path = PathOf(key);
        var temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, json.GetRawText(), cancellationToken).ConfigureAwait(false);
        File.Move(temp, path, overwrite: true);
    }

    /// <inheritdoc />
    public override async ValueTask<AgentSession?> GetSessionAsync(
        AIAgent agent,
        AgentSessionStoreKey key,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        var path = PathOf(key);
        if (!File.Exists(path))
        {
            return null;
        }

        var text = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(text);
        return await agent.DeserializeSessionAsync(document.RootElement.Clone(), cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>Deleting a missing session is a no-op.</remarks>
    public override ValueTask DeleteSessionAsync(
        AIAgent agent,
        AgentSessionStoreKey key,
        CancellationToken cancellationToken = default)
    {
        File.Delete(PathOf(key));
        return ValueTask.CompletedTask;
    }

    private string PathOf(AgentSessionStoreKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        string[] parts =
        [
            key.SessionId,
            .. (key.Partitions ?? new Dictionary<string, string>())
                .OrderBy(p => p.Key, StringComparer.Ordinal)
                .SelectMany(p => new[] { p.Key, p.Value }),
        ];
        return Path.Combine(_directory, KeyDigest.Of(parts) + ".json");
    }
}
