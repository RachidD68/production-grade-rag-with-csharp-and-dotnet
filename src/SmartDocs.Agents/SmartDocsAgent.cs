using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using SmartDocs.Agents.Guardrails;
using SmartDocs.Agents.Memory;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;

namespace SmartDocs.Agents;

/// <summary>
/// The single-agent variant from Ch 19 — a <see cref="ChatClientAgent"/>
/// configured with the SmartDocs retrieval tools (vector + graph + web).
/// The agent autonomously decides which tool(s) to call per query.
///
/// <para>
/// Ch 15 shows two ways to start the agent already grounded in retrieved
/// context, with deliberately different semantics:
/// </para>
/// <list type="bullet">
///   <item><description>
///     <see cref="CreateWithRetrievedContext"/> attaches a framework-native
///     MAF <see cref="RetrievedChunksContextProvider"/>
///     (a <see cref="MessageAIContextProvider"/>) via
///     <see cref="ChatClientAgentOptions.AIContextProviders"/>. MAF prepends the
///     provider's messages to the request, so the chunks are loaded BEFORE the
///     first turn — the right primitive for "retrieval is upstream of the agent".
///   </description></item>
///   <item><description>
///     <see cref="RunWithInjectedChunksAsync(ChatClientAgent, string, ChunkInjectorOptions, RetrievalContext?, CancellationToken)"/> is the from-scratch path: it
///     builds the same grounding by hand as a session preamble, with no
///     dependency on the provider abstraction. Kept for readers who want to see
///     the mechanics explicitly.
///   </description></item>
/// </list>
/// <para>
/// Both differ from MAF's <c>IChatMessageInjector</c> /
/// <see cref="MessageInjectingChatClient"/>, whose semantics are mid-loop:
/// it injects messages into the agent's function-calling loop while it runs,
/// not as a pre-turn preamble.
/// </para>
/// <para>
/// <b>Tools return strings built only from <c>[Source N] {text}</c></b>: no tenant id,
/// access group or offsets reach the prompt. A retrieval tool runs under the ambient
/// <c>RetrievalContext</c>, or begins one from the context carried on the run's options
/// (<see cref="RetrievalContextRunOptions"/>), so its retriever reads through the authorized
/// store. Add <see cref="RetrievalToolGuardExtensions.UseRetrievalToolGuard"/> to refuse and
/// audit calls that have no context. The tool names are in <see cref="SmartDocsAgentTools"/>.
/// </para>
/// </summary>
public static class SmartDocsAgent
{
    public static ChatClientAgent Create(
        IChatClient chat,
        IRetriever vectorRetriever,
        IRetriever? graphRetriever = null,
        IRetriever? webRetriever = null)
    {
        ArgumentNullException.ThrowIfNull(chat);
        ArgumentNullException.ThrowIfNull(vectorRetriever);

        var tools = new List<AITool>
        {
            BuildVectorSearchTool(vectorRetriever),
        };
        if (graphRetriever is not null)
        {
            tools.Add(BuildGraphSearchTool(graphRetriever));
        }
        if (webRetriever is not null)
        {
            tools.Add(BuildWebSearchTool(webRetriever));
        }

        return new ChatClientAgent(
            chatClient: chat.WithRetrievalContextStripped(),
            name: "SmartDocs",
            description: "Contoso SmartDocs knowledge assistant",
            instructions:
                "You are the Contoso SmartDocs assistant. Use the search tools to find relevant " +
                "context, then answer the user's question. Always cite sources using [Source N]. " +
                "If no tool returns useful context, reply: 'I don't know based on the available sources.'",
            tools: tools);
    }

    /// <summary>
    /// Builds a <see cref="ChatClientAgent"/> with the SmartDocs retrieval tools
    /// AND a framework-native <see cref="RetrievedChunksContextProvider"/>
    /// attached via <see cref="ChatClientAgentOptions.AIContextProviders"/>. The
    /// provider pre-loads <paramref name="retrievedChunks"/> into the agent's
    /// context before the first turn — the correct MAF primitive for
    /// "load context up front" when retrieval ran upstream of the agent. The
    /// agent can still call its own tools if the pre-loaded context proves
    /// insufficient.
    /// </summary>
    public static ChatClientAgent CreateWithRetrievedContext(
        IChatClient chat,
        IReadOnlyList<DocumentChunk> retrievedChunks,
        IRetriever vectorRetriever,
        IRetriever? graphRetriever = null,
        IRetriever? webRetriever = null)
    {
        ArgumentNullException.ThrowIfNull(chat);
        ArgumentNullException.ThrowIfNull(retrievedChunks);
        ArgumentNullException.ThrowIfNull(vectorRetriever);

        var tools = new List<AITool>
        {
            BuildVectorSearchTool(vectorRetriever),
        };
        if (graphRetriever is not null)
        {
            tools.Add(BuildGraphSearchTool(graphRetriever));
        }
        if (webRetriever is not null)
        {
            tools.Add(BuildWebSearchTool(webRetriever));
        }

        var options = new ChatClientAgentOptions
        {
            Name = "SmartDocs",
            Description = "Contoso SmartDocs knowledge assistant",
            ChatOptions = new ChatOptions
            {
                Instructions =
                    "You are the Contoso SmartDocs assistant. Use the search tools to find relevant " +
                    "context, then answer the user's question. Always cite sources using [Source N]. " +
                    "If no tool returns useful context, reply: 'I don't know based on the available sources.'",
                Tools = tools,
            },
            AIContextProviders = [new RetrievedChunksContextProvider(retrievedChunks)],
        };

        return new ChatClientAgent(chat.WithRetrievalContextStripped(), options);
    }

    /// <summary>
    /// Builds a <see cref="ChatClientAgent"/> with the SmartDocs retrieval tools AND
    /// a long-term memory <see cref="AIContextProvider"/> attached via
    /// <see cref="ChatClientAgentOptions.AIContextProviders"/>. The provider recalls
    /// durable facts about the caller before each turn and remembers new ones after —
    /// the framework-native way to give the agent memory (Ch 19).
    ///
    /// <para>
    /// Pass <paramref name="memory"/> from
    /// <see cref="SmartDocsMemoryRegistration"/> (the self-hosted
    /// <see cref="SmartDocsMemoryProvider"/>) or MAF's <c>ChatHistoryMemoryProvider</c>;
    /// the agent doesn't care which. Bind the tenant on the session before the first turn
    /// (the self-hosted provider reads the user id from
    /// <see cref="AgentSession.StateBag"/>).
    /// </para>
    /// </summary>
    public static ChatClientAgent CreateWithMemory(
        IChatClient chat,
        AIContextProvider memory,
        IRetriever vectorRetriever,
        IRetriever? graphRetriever = null,
        IRetriever? webRetriever = null)
    {
        ArgumentNullException.ThrowIfNull(chat);
        ArgumentNullException.ThrowIfNull(memory);
        ArgumentNullException.ThrowIfNull(vectorRetriever);

        var tools = new List<AITool>
        {
            BuildVectorSearchTool(vectorRetriever),
        };
        if (graphRetriever is not null)
        {
            tools.Add(BuildGraphSearchTool(graphRetriever));
        }
        if (webRetriever is not null)
        {
            tools.Add(BuildWebSearchTool(webRetriever));
        }

        var options = new ChatClientAgentOptions
        {
            Name = "SmartDocs",
            Description = "Contoso SmartDocs knowledge assistant",
            ChatOptions = new ChatOptions
            {
                Instructions =
                    "You are the Contoso SmartDocs assistant. Use the search tools to find relevant " +
                    "context, then answer the user's question. Always cite sources using [Source N]. " +
                    "If no tool returns useful context, reply: 'I don't know based on the available sources.'",
                Tools = tools,
            },
            AIContextProviders = [memory],
        };

        return new ChatClientAgent(chat.WithRetrievalContextStripped(), options);
    }

    /// <summary>
    /// Runs the agent against a question with optional chunk pre-injection,
    /// built by hand (no context-provider abstraction). When
    /// <paramref name="injectorOptions"/> is supplied, the retriever is called
    /// <i>before</i> the agent and the top-K chunks are folded into a preamble
    /// message on a fresh session. The agent then sees the chunks as
    /// already-known context and can still call its own tools if the preamble
    /// proves insufficient.
    ///
    /// This is the from-scratch counterpart to
    /// <see cref="CreateWithRetrievedContext"/> (which does the same thing
    /// through MAF's <see cref="RetrievedChunksContextProvider"/>). Both load
    /// context BEFORE the first turn — unlike MAF's <c>IChatMessageInjector</c>,
    /// whose injection happens mid function-loop. See Ch 15.
    /// </summary>
    public static Task<string> RunWithInjectedChunksAsync(
        ChatClientAgent agent,
        string question,
        ChunkInjectorOptions injectorOptions,
        CancellationToken cancellationToken = default) =>
        RunWithInjectedChunksAsync(agent, question, injectorOptions, context: null, cancellationToken);

    /// <summary>
    /// <see cref="RunWithInjectedChunksAsync(ChatClientAgent, string, ChunkInjectorOptions, CancellationToken)"/>
    /// as the caller <paramref name="context"/>: the pre-retrieval runs in an ambient scope of
    /// <paramref name="context"/> (so an <c>AuthorizedVectorStore</c> reads as that caller), and
    /// the agent runs with the context on its options (<see cref="RetrievalContextRunOptions"/>),
    /// so its own retrieval tools search as the same caller. With a <see langword="null"/>
    /// context it behaves like the overload without one.
    /// </summary>
    public static async Task<string> RunWithInjectedChunksAsync(
        ChatClientAgent agent,
        string question,
        ChunkInjectorOptions injectorOptions,
        RetrievalContext? context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentException.ThrowIfNullOrWhiteSpace(question);
        ArgumentNullException.ThrowIfNull(injectorOptions);

        IReadOnlyList<RetrievalResult> hits;
        using (context is null ? null : AmbientRetrievalContextAccessor.Begin(context))
        {
            hits = await injectorOptions.Retriever
                .RetrieveAsync(question, injectorOptions.TopK, cancellationToken)
                .ConfigureAwait(false);
        }

        var preamble = string.Join(
            "\n",
            hits.Select((h, i) => $"[Source {i + 1}] {h.Chunk.Text}"));

        var session = await agent.CreateSessionAsync(cancellationToken).ConfigureAwait(false);

        // Seed the session with the injected context as a hidden user-side
        // preamble. The agent's instructions already direct it to cite
        // [Source N] markers, so this preamble flows naturally into the answer.
        var firstTurn =
            $"Pre-retrieved context (use these as your [Source N] citations):\n{preamble}\n\nQuestion: {question}";

        var result = await agent
            .RunAsync(firstTurn, session, options: context is null ? null : new AgentRunOptions().With(context), cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        return result.Text ?? string.Empty;
    }

    private static AIFunction BuildVectorSearchTool(IRetriever retriever) =>
        AIFunctionFactory.Create(
            async (string query, int topK) =>
            {
                using var scope = AgentRetrievalContext.BeginCurrent();
                var hits = await retriever.RetrieveAsync(query, Math.Clamp(topK, 1, 10)).ConfigureAwait(false);
                return string.Join("\n",
                    hits.Select((h, i) => $"[Source {i + 1}] {h.Chunk.Text}"));
            },
            name: SmartDocsAgentTools.VectorSearch,
            description: "Dense vector search over the SmartDocs knowledge base. Use for general 'what is / how does' questions.");

    private static AIFunction BuildGraphSearchTool(IRetriever retriever) =>
        AIFunctionFactory.Create(
            async (string query, int topK) =>
            {
                using var scope = AgentRetrievalContext.BeginCurrent();
                var hits = await retriever.RetrieveAsync(query, Math.Clamp(topK, 1, 10)).ConfigureAwait(false);
                return string.Join("\n",
                    hits.Select((h, i) => $"[Graph {i + 1}] {h.Chunk.Text}"));
            },
            name: SmartDocsAgentTools.GraphSearch,
            description: "Knowledge-graph traversal. Use for relationship questions: 'who reports to X', 'which contracts reference Y'.");

    private static AIFunction BuildWebSearchTool(IRetriever retriever) =>
        AIFunctionFactory.Create(
            async (string query) =>
            {
                var hits = await retriever.RetrieveAsync(query, 5).ConfigureAwait(false);
                return string.Join("\n",
                    hits.Select((h, i) => $"[Web {i + 1}] {h.Chunk.Text}"));
            },
            name: SmartDocsAgentTools.WebSearch,
            description: "Search the public web. Use only when the question explicitly asks about external sources or current events.");
}

/// <summary>
/// Options for <see cref="SmartDocsAgent.RunWithInjectedChunksAsync(ChatClientAgent, string, ChunkInjectorOptions, RetrievalContext?, CancellationToken)"/>.
/// Pairs a retriever with the top-K count for the hand-built pre-turn
/// preamble (see Ch 15; the framework-native equivalent is
/// <see cref="RetrievedChunksContextProvider"/>).
/// </summary>
public sealed record ChunkInjectorOptions(IRetriever Retriever, int TopK = 5)
{
    public IRetriever Retriever { get; init; } = Retriever
        ?? throw new ArgumentNullException(nameof(Retriever));

    public int TopK { get; init; } = TopK >= 1 ? TopK
        : throw new ArgumentOutOfRangeException(nameof(TopK), "Top-K must be at least 1.");
}
