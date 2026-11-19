// SmartDocsCompaction, SmartDocsSessionKeys and InMemoryPartitionedAgentSessionStore are [Experimental("MAAI001")]; this sample shows them.
#pragma warning disable MAAI001

using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using SmartDocs.Agents.Context;
using SmartDocs.Agents.Guardrails;
using SmartDocs.Agents.Sessions;
using SmartDocs.Agents.Telemetry;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;

namespace RagInDotNet.Samples.Ch19_MultiAgentOrchestration;

/// <summary>
/// The conversational side of the sample: one research assistant that keeps a session
/// across turns. Its sessions are stored per (tenant, subject) and erased by subject;
/// a compaction provider keeps a long conversation inside the context window.
/// </summary>
public static class Conversation
{
    /// <summary>The session id the sample saves under (partitioned by tenant and subject).</summary>
    public const string SessionId = "ch19-research";

    /// <summary>The assistant's context window, in tokens (small, so the offline run compacts).</summary>
    public const int MaxContextWindowTokens = 1_000;

    /// <summary>The assistant's maximum output, in tokens.</summary>
    public const int MaxOutputTokens = 200;

    /// <summary>
    /// The research assistant: a chat agent with the guarded
    /// <see cref="SmartDocs.Agents.SmartDocsAgentTools.VectorSearch"/> tool, a
    /// <see cref="SmartDocsCompaction"/> provider and OpenTelemetry.
    /// </summary>
    public static AIAgent BuildAssistant(IChatClient chat, IRetriever retriever)
    {
        ArgumentNullException.ThrowIfNull(chat);
        ArgumentNullException.ThrowIfNull(retriever);

        var agent = new ChatClientAgent(chat, new ChatClientAgentOptions
        {
            Name = "assistant",
            Description = "Answers follow-up questions over the SmartDocs knowledge base.",
            ChatOptions = new ChatOptions
            {
                Instructions = "ROLE:assistant Answer from the vector_search results only, citing [Source N].",
                Tools = [Orchestration.VectorSearchTool(retriever)],
            },
            AIContextProviders = [SmartDocsCompaction.Create(MaxContextWindowTokens, MaxOutputTokens)],
        });
        return agent.AsBuilder().UseRetrievalToolGuard().UseSmartDocsTelemetry().Build();
    }

    /// <summary>What the session demo observed.</summary>
    /// <param name="RestoredForOwner">The owner's key loaded the saved session.</param>
    /// <param name="HistoryCarriedOver">The restored session still held the earlier turn.</param>
    /// <param name="OtherTenantSeesIt">The same session id under another tenant loaded it.</param>
    /// <param name="OtherSubjectSeesIt">The same session id under another subject loaded it.</param>
    /// <param name="ErasedForOwner">Sessions deleted by the owner's erasure.</param>
    /// <param name="RemainingForOwner">Sessions left for the owner after erasure.</param>
    public sealed record SessionReport(
        bool RestoredForOwner,
        bool HistoryCarriedOver,
        bool OtherTenantSeesIt,
        bool OtherSubjectSeesIt,
        int ErasedForOwner,
        int RemainingForOwner);

    /// <summary>
    /// Runs one turn for <paramref name="owner"/>, saves the session under
    /// <see cref="SmartDocsSessionKeys.For"/>, tries to load it with the same session id
    /// for another tenant and another subject, continues it for the owner, then erases
    /// every session of the owner.
    /// </summary>
    public static async Task<SessionReport> RunSessionsAsync(
        AIAgent assistant,
        RoleScriptedChatClient chat,
        RetrievalContext owner,
        RetrievalContext otherTenant,
        RetrievalContext otherSubject,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(assistant);
        ArgumentNullException.ThrowIfNull(chat);
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(otherTenant);
        ArgumentNullException.ThrowIfNull(otherSubject);

        var store = new InMemoryPartitionedAgentSessionStore();
        const string firstQuestion = "How many vacation days do I get?";

        var session = await assistant.CreateSessionAsync(cancellationToken).ConfigureAwait(false);
        await assistant.RunAsync(firstQuestion, session, new AgentRunOptions().With(owner), cancellationToken).ConfigureAwait(false);
        await store.SaveSessionAsync(assistant, SmartDocsSessionKeys.For(owner, SessionId), session, cancellationToken).ConfigureAwait(false);

        var foreignTenant = await store.GetSessionAsync(assistant, SmartDocsSessionKeys.For(otherTenant, SessionId), cancellationToken).ConfigureAwait(false);
        var foreignSubject = await store.GetSessionAsync(assistant, SmartDocsSessionKeys.For(otherSubject, SessionId), cancellationToken).ConfigureAwait(false);
        var restored = await store.GetSessionAsync(assistant, SmartDocsSessionKeys.For(owner, SessionId), cancellationToken).ConfigureAwait(false);

        var historyCarriedOver = false;
        if (restored is not null)
        {
            await assistant.RunAsync("Can unused vacation days be carried over?", restored, new AgentRunOptions().With(owner), cancellationToken).ConfigureAwait(false);
            historyCarriedOver = chat.AssistantRequests.Last().Any(m => m.Text.Contains(firstQuestion, StringComparison.Ordinal));
        }

        var erased = await store.DeleteAllForSubjectAsync(owner.TenantId, owner.SubjectId, cancellationToken).ConfigureAwait(false);
        return new SessionReport(
            restored is not null,
            historyCarriedOver,
            foreignTenant is not null,
            foreignSubject is not null,
            erased,
            store.CountFor(owner.TenantId, owner.SubjectId));
    }

    /// <summary>What the long conversation forwarded to the model on its last turn.</summary>
    /// <param name="Turns">The number of user turns.</param>
    /// <param name="UncompactedLastRequestMessages">What the last turn's request would carry with no compaction (4 messages per earlier turn plus the question).</param>
    /// <param name="LastRequestMessages">What it actually carried.</param>
    /// <param name="LastRequestEstimatedTokens">Its size, estimated at 4 characters per token plus 4 per message.</param>
    /// <param name="ToolPairsIntact">Every forwarded tool call had its result, and every result its call.</param>
    public sealed record CompactionReport(
        int Turns,
        int UncompactedLastRequestMessages,
        int LastRequestMessages,
        int LastRequestEstimatedTokens,
        bool ToolPairsIntact);

    /// <summary>Runs <paramref name="turns"/> questions in one session and measures what the model was sent.</summary>
    public static async Task<CompactionReport> RunLongConversationAsync(
        AIAgent assistant,
        RoleScriptedChatClient chat,
        RetrievalContext context,
        int turns,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(assistant);
        ArgumentNullException.ThrowIfNull(chat);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentOutOfRangeException.ThrowIfLessThan(turns, 2);

        string[] questions =
        [
            "How many vacation days do I get?",
            "How many days a week can I work from home?",
            "What are the core hours for remote work?",
            "Can unused vacation days be carried over?",
        ];
        var options = new AgentRunOptions().With(context);
        var session = await assistant.CreateSessionAsync(cancellationToken).ConfigureAwait(false);
        var before = chat.AssistantRequests.Count;
        for (var turn = 0; turn < turns; turn++)
        {
            var question = $"Turn {turn + 1}: {questions[turn % questions.Length]}";
            await assistant.RunAsync(question, session, options, cancellationToken).ConfigureAwait(false);
        }

        var requests = chat.AssistantRequests.Skip(before).ToList();
        var last = requests[^1];
        var pairsIntact = requests.All(request =>
        {
            var calls = request.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Select(c => c.CallId).ToHashSet(StringComparer.Ordinal);
            var results = request.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.CallId).ToHashSet(StringComparer.Ordinal);
            return calls.SetEquals(results);
        });
        return new CompactionReport(turns, (4 * (turns - 1)) + 1, last.Count, EstimatedTokens(last), pairsIntact);
    }

    private static int EstimatedTokens(IEnumerable<ChatMessage> messages) =>
        messages.Sum(m => 4 + (m.Contents.Sum(c => c switch
        {
            TextContent t => t.Text.Length,
            FunctionResultContent r => r.Result?.ToString()?.Length ?? 0,
            FunctionCallContent f => f.Name.Length + 32,
            _ => 0,
        }) / 4));
}
