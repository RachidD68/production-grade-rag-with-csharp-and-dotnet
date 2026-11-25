# Citation evidence types and the agent search provider

Companion reference for the book chapter *Context Assembly, Citations, and Streaming*. The
chapter keeps the decisions (budget every token source, stream evidence first, one terminal state
per stream, never treat a parsed marker as a verified citation), the failure modes and the
code-reading path through `RagPipeline`, `PromptTemplateEngine`, `CitationPipeline` and the SSE
endpoint. This page keeps the type-level detail it points to.

## `CitationStatus`

```csharp
// from src/SmartDocs.Generation/Citations/Citation.cs
public enum CitationStatus
{
    Unverified = 0,
    Supported = 1,
    Unsupported = 2,
    InvalidMarker = 3,
    ChangedSinceAnswer = 4,
    Withheld = 5,
}
```

| Status | Set by | Meaning |
|---|---|---|
| `Unverified` (0, the default) | `CitationPipeline.ExtractCitations` | A marker resolved to a source in the prompt; nothing checked support. Zero on purpose, so an unchecked citation can never be read as support. |
| `Supported` / `Unsupported` | an `ICitationVerifier` via `CitationPipeline.VerifyAsync` | A verifier judged the claim against the pinned source. |
| `InvalidMarker` | `ExtractCitations` | The marker pointed past the source list (for example `[Source 4]` with three sources). Recorded, not dropped, so an evaluation can count invented sources. |
| `ChangedSinceAnswer` | `CitationEvidence.Check` (replays) | The current row's text hash, tenant or version differs from the pin. |
| `Withheld` | `CitationReauthorizer` (replays) | The caller may no longer see the cited row; claim text and title are blanked, the pin is kept. |

Labels round-trip through `CitationStatusLabels.ToLabel` / `Parse`; JSON uses
`JsonStringEnumConverter`, so the status arrives on the wire as a string.

## `EvidenceIdentity` and `Citation.Evidence`

`EvidenceIdentity` is the record a citation, a cache entry and an audit row all pin.

```csharp
// from src/SmartDocs.Core/Documents/EvidenceIdentity.cs
public sealed record EvidenceIdentity(
    string? TenantId,
    string DocumentId,
    string? DocumentVersion,
    string ContentSha256,
    EvidenceLocator Locator,
    string ChunkId,
    string? IndexGeneration)
{
    public StorageKey StorageKey => new(TenantId, ChunkId, DocumentVersion);
    // ...
}
```

`Citation.Evidence` is a projection over the citation's own fields, not a second stored copy, so
the two can never disagree:

```csharp
// from src/SmartDocs.Generation/Citations/Citation.cs
[JsonIgnore]
public EvidenceIdentity? Evidence => ContentSha256 is { } sha
    ? new EvidenceIdentity(
        TenantId,
        DocumentId,
        DocumentVersion,
        sha,
        new EvidenceLocator(StartCharOffset ?? 0, EndCharOffset ?? 0),
        ChunkId,
        IndexGeneration)
    : null;
```

`CitationEvidence` (same file) is the helper surface:

- `Sha256(string text)` — the content hash stamped at extraction time.
- `Pins(Citation, EvidenceIdentity)` — compares the storage key and the content hash. Use it
  instead of `==`: locators can differ in detail and the index generation changes on
  re-embedding, so record equality flags unchanged evidence.
- `Check(Citation, DocumentChunk? current)` — returns `ChangedSinceAnswer` when the current row's
  hash, tenant or version differs from the pin. It cannot detect a row rewritten with forged
  stamps by a writer that bypassed ingestion; write access to the vector store is a security
  boundary.

## Agent search: `SmartDocsTextSearch`

`src/SmartDocs.Agents/Context/SmartDocsTextSearch.cs` builds a Microsoft Agent Framework
`TextSearchProvider` (MAF's built-in RAG context provider) over a SmartDocs `IRetriever`:

```csharp
// from src/SmartDocs.Agents/Context/SmartDocsTextSearch.cs
public static TextSearchProvider Create(
    IRetriever retriever,
    // ... (context provider, topK, search behavior, logger factory)
{
    // ...
    async Task<IEnumerable<TextSearchProvider.TextSearchResult>> SearchAsync(string query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (resolve() is not { } context)
        {
            return [];
        }

        using var scope = AmbientRetrievalContextAccessor.Begin(context);
        var hits = await retriever.RetrieveAsync(query, topK, cancellationToken).ConfigureAwait(false);
        return
        [
            .. hits.Select(hit => new TextSearchProvider.TextSearchResult
            {
                Text = hit.Chunk.Text,
                SourceName = hit.Chunk.Metadata.Title,
                SourceLink = "smartdocs://chunk/" + Uri.EscapeDataString(hit.Chunk.ChunkId),
            }),
        ];
    }

    return new TextSearchProvider(SearchAsync, new TextSearchProviderOptions { SearchTime = behavior }, loggerFactory);
}
```

- No retrieval context means no results (deny by default).
- The search runs inside an ambient scope, so the retriever reads through the same authorized
  store as the API.
- `SourceLink` is stable and escaped: `leave#0` becomes `smartdocs://chunk/leave%230`.
- The alternative is SmartDocs' own `RetrievedChunksContextProvider`
  (`src/SmartDocs.Agents/RetrievedChunksContextProvider.cs`, a MAF `MessageAIContextProvider`),
  which injects chunks retrieved upstream as one system message of `[Source N]` lines. Attach
  either through `ChatClientAgentOptions.AIContextProviders`.
- Neither provider parses or verifies citations; a cited agent answer still needs
  `CitationPipeline` and, if you want `Supported`, a verifier.

## The SSE endpoint's `citations` and `done` arms

*Added 2026-11-25; the chapter shows the endpoint with these two arms elided.*

```csharp
// from src/SmartDocs.Api/Program.cs
            // citations and done carry the same RequestId and IndexGeneration as /api/ask. A
            // replayed answer (a response-cache hit) has no stamps: the request's context fills them.
            RagStreamEventKind.Citations => new SseItem<string>(
                System.Text.Json.JsonSerializer.Serialize(
                    new StreamCitations(
                        ev.Citations ?? [],
                        ev.RequestId ?? contexts.Current?.RequestId,
                        ev.IndexGeneration ?? contexts.Current?.IndexGeneration),
                    System.Text.Json.JsonSerializerOptions.Web),
                "citations"),
            RagStreamEventKind.Done => new SseItem<string>(
                System.Text.Json.JsonSerializer.Serialize(
                    new StreamDone(
                        ev.RequestId ?? contexts.Current?.RequestId,
                        ev.IndexGeneration ?? contexts.Current?.IndexGeneration,
                        ev.QueryId,
                        ev.Strategy),
                    System.Text.Json.JsonSerializerOptions.Web),
                "done"),
```

## Replays: what a withheld answer looks like

`CitationReauthorizer` re-checks every cited row under the caller's current entitlements. A
denied citation becomes `Withheld` (claim text and title blanked, pin kept: the pin is identity,
not content). Because an answer can draw on a source without citing it, any denial replaces the
whole answer with the fixed text
`[Answer withheld: it draws on sources you are no longer permitted to see.]` and sets
`RagResponse.AnswerWithheld`. How fresh the entitlements are (token claims, the guard's
entitlement cache, the revocation gap) is documented with the authorization chapter in
`ch13-authorization-reference.md`.
