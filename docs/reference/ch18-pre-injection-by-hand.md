# Chunk pre-injection by hand (`RunWithInjectedChunksAsync`)

Companion to Chapter 18, *Measured RAG Enhancements*, section "Chunk pre-injection:
loading context before the first turn". The chapter teaches the framework-native
path (`RetrievedChunksContextProvider`, a `MessageAIContextProvider`); this page
keeps the from-scratch path that the `samples/ChatMessageInjector` sample runs as
its second variant.

## What it does

`SmartDocsAgent.RunWithInjectedChunksAsync` folds the same `[Source N]` preamble
into the first user turn by hand, which makes the session API concrete:

- `CreateSessionAsync` opens the session;
- `RunAsync` takes the message, the session, the run options (here carrying the
  caller's `RetrievalContext`) and the cancellation token.

The pre-retrieval runs inside an ambient scope of the caller's context
(`AmbientRetrievalContextAccessor.Begin`), so the upstream retriever is the
authorized composition, and the run options carry the same context on to the
agent's tools.

## The listing

```csharp
// from src/SmartDocs.Agents/SmartDocsAgent.cs
public static async Task<string> RunWithInjectedChunksAsync(
    ChatClientAgent agent,
    string question,
    ChunkInjectorOptions injectorOptions,
    RetrievalContext? context,
    CancellationToken cancellationToken = default)
{
    // ...
    using (context is null ? null : AmbientRetrievalContextAccessor.Begin(context))
    {
        hits = await injectorOptions.Retriever
            .RetrieveAsync(question, injectorOptions.TopK, cancellationToken)
            .ConfigureAwait(false);
    }
    // ...
    var session = await agent.CreateSessionAsync(cancellationToken).ConfigureAwait(false);
    // ...
    var firstTurn =
        $"Pre-retrieved context (use these as your [Source N] citations):\n{preamble}\n\nQuestion: {question}";

    var result = await agent
        .RunAsync(firstTurn, session, options: context is null ? null : new AgentRunOptions().With(context), cancellationToken: cancellationToken)
        .ConfigureAwait(false);

    return result.Text ?? string.Empty;
}
```

## Observed output

`dotnet run --project samples/ChatMessageInjector -c Release` (offline stub chat
client, three-chunk HR corpus), run 2026-11-22: both paths print the same
grounded answer, because the stub answers only when it finds the
`Pre-retrieved context` marker, as a system message on the provider path and
inside the first user turn on this one.
