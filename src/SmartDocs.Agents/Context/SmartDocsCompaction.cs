using System.Diagnostics.CodeAnalysis;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.Logging;

namespace SmartDocs.Agents.Context;

/// <summary>
/// Keeps a long agent conversation inside the model's context window with MAF's
/// <see cref="CompactionProvider"/> over a <see cref="ContextWindowCompactionStrategy"/>.
/// Compaction groups a tool call with its result, so a pair is kept or dropped together.
/// </summary>
/// <remarks>
/// Experimental because every public type of <c>Microsoft.Agents.AI.Compaction</c>
/// (<see cref="CompactionProvider"/>, <see cref="ContextWindowCompactionStrategy"/>) is
/// <c>[Experimental("MAAI001")]</c>.
/// </remarks>
[Experimental("MAAI001")]
public static class SmartDocsCompaction
{
    /// <summary>The session-state key the provider keeps its state under.</summary>
    public const string StateKey = "smartdocs.compaction";

    /// <summary>
    /// <c>new CompactionProvider(new ContextWindowCompactionStrategy(maxContextWindowTokens, maxOutputTokens), StateKey)</c>,
    /// with the framework's default eviction and truncation thresholds.
    /// </summary>
    /// <param name="maxContextWindowTokens">The model's context window, in tokens.</param>
    /// <param name="maxOutputTokens">The model's maximum output, in tokens.</param>
    /// <param name="loggerFactory">Optional logger factory.</param>
    public static AIContextProvider Create(int maxContextWindowTokens, int maxOutputTokens, ILoggerFactory? loggerFactory = null) =>
        new CompactionProvider(
            new ContextWindowCompactionStrategy(maxContextWindowTokens, maxOutputTokens),
            StateKey,
            loggerFactory);
}
