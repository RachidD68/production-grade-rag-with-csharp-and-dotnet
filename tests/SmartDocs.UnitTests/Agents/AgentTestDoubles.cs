using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Retrieval;
using SmartDocs.Retrieval.Authorization;
using SmartDocs.UnitTests.Authorization;
using SmartDocs.UnitTests.Mcp;

namespace SmartDocs.UnitTests.Agents;

/// <summary>Builders for contexts and stamped chunks shared by the agent boundary tests.</summary>
internal static class AgentFixtures
{
    public static RetrievalContext Context(
        string tenant = "tenant-a",
        string subject = "user-x",
        string requestId = "req-1",
        params string[] groups) => new()
        {
            TenantId = tenant,
            SubjectId = subject,
            Security = new SecurityContext("Confidential"),
            Groups = groups.ToImmutableHashSet(StringComparer.Ordinal),
            AclPolicyVersion = new Entitlements(new SecurityContext("Confidential"), groups.ToImmutableHashSet(StringComparer.Ordinal)).PolicyVersion,
            IndexGeneration = "g-1",
            PhysicalIndexName = "smartdocs__g-1",
            RequestId = requestId,
        };

    public static RetrievalResult Hit(string id, string text, string? tenant, string? accessGroup = null, double score = 0.9)
    {
        var metadata = new DocumentMetadata(id, "hr", "HR", "Paris", "Internal", "Policy", 2026, "author",
            new DateOnly(2026, 1, 1), "Title " + id)
        {
            TenantId = tenant,
            AccessGroup = accessGroup,
        };
        return new RetrievalResult(new DocumentChunk(id + "#0", id, 0, text, 0, text.Length, metadata), score);
    }
}

/// <summary>
/// A retriever over the real authorized reader path: <see cref="DenseRetriever"/> over
/// <see cref="AuthorizedVectorStore"/> over the pinned in-memory index of an
/// <see cref="AuthorizationWorld"/>, checked by the full <c>DisclosureGuard</c>
/// (entitlements re-read with a TTL, metadata, ownership, published version). The corpus
/// rows are published into the world on first use. A search needs the ambient context
/// (none throws <see cref="RetrievalContextRequiredException"/>), and the context's subject
/// must be granted in <see cref="World"/> (<see cref="Grant"/>), or it is denied everything.
/// </summary>
internal sealed class AuthorizedStoreRetriever : IRetriever
{
    private readonly AmbientRetrievalContextAccessor _accessor = new();
    private readonly RetrievalResult[] _corpus;
    private readonly DenseRetriever _inner;
    private readonly Lazy<Task> _published;

    public AuthorizedStoreRetriever(params RetrievalResult[] corpus)
        : this(new AuthorizationWorld(), corpus)
    {
    }

    public AuthorizedStoreRetriever(AuthorizationWorld world, params RetrievalResult[] corpus)
    {
        World = world;
        _corpus = corpus;
        _inner = new DenseRetriever(
            new McpBoundaryTests.AxisEmbeddingService(),
            new AuthorizedVectorStore(world.Store, world.Accessor, world.Guard));
        _published = new Lazy<Task>(PublishCorpusAsync);
    }

    /// <summary>The store, registry, entitlement source and guard the search runs against.</summary>
    public AuthorizationWorld World { get; }

    public int Calls { get; private set; }

    public ConcurrentQueue<RetrievalContext> SeenContexts { get; } = new();

    public Func<CancellationToken, Task>? Delay { get; init; }

    public string Strategy => "authorized-store";

    /// <summary>Grant the context's subject exactly the context's clearance and groups; returns the context.</summary>
    public RetrievalContext Grant(RetrievalContext context)
    {
        World.Entitlements.Set(context.TenantId, context.SubjectId, new Entitlements(context.Security, context.Groups));
        return context;
    }

    public async Task<IReadOnlyList<RetrievalResult>> RetrieveAsync(string query, int topK, CancellationToken cancellationToken = default)
    {
        Calls++;
        var context = _accessor.Current ?? throw new RetrievalContextRequiredException(DisclosureBoundary.VectorSearch);
        SeenContexts.Enqueue(context);
        if (Delay is not null)
        {
            await Delay(cancellationToken).ConfigureAwait(false);
        }
        await _published.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await _inner.RetrieveAsync(query, topK, cancellationToken).ConfigureAwait(false);
    }

    private async Task PublishCorpusAsync()
    {
        foreach (var row in _corpus)
        {
            var metadata = row.Chunk.Metadata;
            await World.PublishAsync(metadata.TenantId!, row.Chunk.DocumentId, row.Chunk.Text, AuthorizationWorld.Axis(0),
                metadata.ConfidentialityLevel, metadata.AccessGroup).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// A scripted model. On a user turn it calls <see cref="ToolName"/> (when set); once the
/// last message carries a tool result it answers <c>"answer: {result}"</c>. Every request
/// is recorded, so tests can read exactly what reached the model.
/// </summary>
internal sealed class ScriptedToolCallingChatClient : IChatClient
{
    private int _callIds;

    public string? ToolName { get; set; }

    public Dictionary<string, object?> ToolArguments { get; } = new(StringComparer.Ordinal) { ["query"] = "leave policy", ["topK"] = 3 };

    public ConcurrentQueue<IReadOnlyList<ChatMessage>> Requests { get; } = new();

    /// <summary>The <see cref="ChatOptions"/> of every request, exactly as the provider received them.</summary>
    public ConcurrentQueue<ChatOptions?> Options { get; } = new();

    public Func<IReadOnlyList<ChatMessage>, string>? Answer { get; set; }

    public ChatClientMetadata Metadata { get; } = new("scripted-tools");

    /// <summary>The text of every tool result the model was shown.</summary>
    public IEnumerable<string> ToolResults =>
        Requests.SelectMany(r => r).SelectMany(m => m.Contents).OfType<FunctionResultContent>()
            .Select(r => r.Result?.ToString() ?? string.Empty);

    /// <summary>Every message text the model was shown.</summary>
    public string AllText =>
        string.Join("\n", Requests.SelectMany(r => r).Select(m => m.Text));

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var list = messages.ToList();
        Requests.Enqueue(list);
        Options.Enqueue(options);
        return Task.FromResult(new ChatResponse(Respond(list)));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        foreach (var update in response.ToChatResponseUpdates())
        {
            yield return update;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose() { }

    private ChatMessage Respond(List<ChatMessage> messages)
    {
        var last = messages[^1];
        if (last.Contents.OfType<FunctionResultContent>().FirstOrDefault() is { } result)
        {
            return new ChatMessage(ChatRole.Assistant, "answer: " + result.Result);
        }
        if (ToolName is not null && last.Role == ChatRole.User && last.Contents.OfType<TextContent>().Any())
        {
            var callId = "call-" + Interlocked.Increment(ref _callIds);
            return new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(callId, ToolName, new Dictionary<string, object?>(ToolArguments))]);
        }
        return new ChatMessage(ChatRole.Assistant, Answer?.Invoke(messages) ?? "ok");
    }
}
