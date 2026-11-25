# Appendix H reference: how the callers parse two index-time prompts

Moved out of Appendix H (Prompt Engineering Patterns) of the second edition. The
appendix keeps each prompt and what its clauses do; this page keeps the
class-level parsing details behind two of them.

## Entity extraction (`EntityExtractor`, `src/SmartDocs.Retrieval/Graph/EntityExtractor.cs`)

The extractor's primary path is Microsoft.Extensions.AI structured output,
requested with `useJsonSchemaResponseFormat` set to `false` so local models without
native JSON-schema support still work. The typed schema binds relations as
`FromId` and `ToId`, while the prompt asks for `"from"` and `"to"`, so when a model
follows the prompt literally the typed bind loses every edge. The extractor
detects exactly that case, declines the typed result, and falls through to a
lenient manual parse that maps `"from"` and `"to"` onto `FromId` and `ToId`.

## Hypothetical questions (`QueryIndexingStrategy`, `src/SmartDocs.Ingestion/Indexing/Strategies.cs`)

The question count is interpolated from `QuestionsPerChunk`, which defaults to
three, and the output is one question per line rather than JSON. Line-per-item is
the right contract at index time: a malformed JSON reply would cost the whole
chunk, whereas a malformed line costs one question.

The code does not trust the prompt to be obeyed. Models add an intro line, repeat
a question, or write five when asked for three, so the strategy skips
case-insensitive duplicates and stops at `QuestionsPerChunk`. That keeps the row
ordinals in `0` to `QuestionsPerChunk - 1`, which is what lets a re-index or an
erasure find every row the strategy could have written for a chunk.

## The faithfulness judge's verdict parser (`GenerationEvaluator.ParseVerdict`, `src/SmartDocs.Evaluation/GenerationEvaluator.cs`)

*Moved from Appendix H in November 2026.* `AssessAsync` hands each judge reply to
`ParseVerdict`. What happens to a reply that is none of the three tokens depends on
`RejectUnparsableVerdicts`:

```csharp
var verdict = (judgeText ?? string.Empty).Trim().ToUpperInvariant();
if (verdict.StartsWith("SUPPORTED", StringComparison.Ordinal))
{
    return ClaimVerdict.Supported;
}
if (verdict.StartsWith("NOT_SUPPORTED", StringComparison.Ordinal))
{
    return ClaimVerdict.NotSupported;
}
if (!rejectUnparsable || verdict.StartsWith("PARTIALLY_SUPPORTED", StringComparison.Ordinal))
{
    return ClaimVerdict.PartiallySupported;
}
throw new FormatException(judgeText is null
    ? "The judge returned no text, which is not SUPPORTED, PARTIALLY_SUPPORTED or NOT_SUPPORTED."
    : $"The judge returned '{Shorten(verdict)}', which is not SUPPORTED, PARTIALLY_SUPPORTED or NOT_SUPPORTED.");
```

With the default `false`, an off-vocabulary reply becomes half credit. The eval runner
(`tools/eval-runner/EvalHarness.cs`) and the evaluation samples construct the evaluator
with `RejectUnparsableVerdicts = true`, so such a reply, or an empty one, is recorded as a
judge error and the gate refuses to rule on the run.

## The citation verifier's verdict mapping (`ChatClientCitationVerifier`, `src/SmartDocs.Generation/Citations/ICitationVerifier.cs`)

```csharp
return verdict switch
{
    "SUPPORTED" => CitationStatus.Supported,
    "UNSUPPORTED" => CitationStatus.Unsupported,
    _ => CitationStatus.Unverified,
};
```
