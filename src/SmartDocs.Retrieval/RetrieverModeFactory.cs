using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Retrieval.Authorization;

namespace SmartDocs.Retrieval;

/// <summary>
/// Selects a retrieval strategy by name — <c>"dense"</c>, <c>"sparse"</c>, or
/// <c>"hybrid"</c> — from the dense and sparse legs the caller already built.
/// This is the small, tested factory behind the chapter's "pick dense / sparse /
/// hybrid by config" idea: rather than registering one fixed <see cref="IRetriever"/>,
/// resolve the mode from configuration at composition time.
///
/// <para>
/// Standalone on purpose — it does not touch the existing DI registration in a
/// breaking way and adds no <c>SmartDocsOptions.Retrieval.Mode</c> that could
/// collide with the rest of the configuration surface. Wire it into DI with a
/// one-liner: <c>services.AddSingleton&lt;IRetriever&gt;(sp =&gt;
/// RetrieverModeFactory.Create(mode, sp.GetRequiredService&lt;DenseRetriever&gt;(), …));</c>
/// </para>
/// <para>
/// In a multi-tenant host, use the overload that takes an
/// <see cref="IRetrievalContextAccessor"/> and an <see cref="IDisclosureGuard"/>. The
/// sparse leg keeps its own in-process index, so <c>sparse</c> and <c>hybrid</c> come
/// back wrapped in <see cref="AuthorizingRetriever"/> (boundary
/// <see cref="DisclosureBoundary.VectorSearch"/>); <c>dense</c> is returned as given,
/// because it reads through the authorized reader store.
/// </para>
/// </summary>
public static class RetrieverModeFactory
{
    /// <summary>The retrieval modes this factory understands.</summary>
    public static readonly IReadOnlyList<string> SupportedModes = ["dense", "sparse", "hybrid"];

    /// <summary>
    /// Build the retriever for <paramref name="mode"/>.
    /// </summary>
    /// <param name="mode">
    /// One of <c>"dense"</c>, <c>"sparse"</c>, or <c>"hybrid"</c>
    /// (case-insensitive, surrounding whitespace ignored).
    /// </param>
    /// <param name="dense">The dense retrieval leg (used by <c>dense</c> and <c>hybrid</c>).</param>
    /// <param name="sparse">The sparse retrieval leg (used by <c>sparse</c> and <c>hybrid</c>).</param>
    /// <param name="merger">
    /// Optional RRF merger for the <c>hybrid</c> mode. Ignored by <c>dense</c> and
    /// <c>sparse</c>; defaults to a fresh <see cref="RrfMerger"/> when omitted.
    /// </param>
    /// <returns>The selected <see cref="IRetriever"/>.</returns>
    /// <exception cref="ArgumentException">If <paramref name="mode"/> is not a supported mode.</exception>
    public static IRetriever Create(
        string mode,
        IRetriever dense,
        IRetriever sparse,
        RrfMerger? merger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mode);
        ArgumentNullException.ThrowIfNull(dense);
        ArgumentNullException.ThrowIfNull(sparse);

        return mode.Trim().ToLowerInvariant() switch
        {
            "dense" => dense,
            "sparse" => sparse,
            "hybrid" => new HybridRetriever(dense, sparse, merger),
            _ => throw new ArgumentException(
                $"Unknown retriever mode '{mode}'. Supported modes: {string.Join(", ", SupportedModes)}.",
                nameof(mode)),
        };
    }

    /// <summary>
    /// Build the retriever for <paramref name="mode"/> with the retriever-exit check:
    /// <c>sparse</c> and <c>hybrid</c> are wrapped in <see cref="AuthorizingRetriever"/>
    /// (never twice), <c>dense</c> is returned as given.
    /// </summary>
    /// <param name="mode">One of <c>"dense"</c>, <c>"sparse"</c>, or <c>"hybrid"</c>.</param>
    /// <param name="dense">The dense leg; it must read through the authorized reader store.</param>
    /// <param name="sparse">The sparse leg, which queries its own index.</param>
    /// <param name="accessor">The ambient retrieval-context accessor.</param>
    /// <param name="guard">The disclosure guard.</param>
    /// <param name="merger">Optional RRF merger for the <c>hybrid</c> mode.</param>
    /// <returns>The selected <see cref="IRetriever"/>.</returns>
    /// <exception cref="ArgumentException">If <paramref name="mode"/> is not a supported mode.</exception>
    /// <remarks>
    /// The fused <c>hybrid</c> output crosses the check once, after fusion. A sparse-only
    /// hit that the guard denies is dropped there, so the caller can receive fewer than
    /// <c>topK</c> results. The dense leg's rows cross the guard a second time here,
    /// which costs one more batched guard call per query.
    /// </remarks>
    public static IRetriever Create(
        string mode,
        IRetriever dense,
        IRetriever sparse,
        IRetrievalContextAccessor accessor,
        IDisclosureGuard guard,
        RrfMerger? merger = null)
    {
        ArgumentNullException.ThrowIfNull(accessor);
        ArgumentNullException.ThrowIfNull(guard);

        var selected = Create(mode, dense, sparse, merger);
        return ReferenceEquals(selected, dense) || selected is AuthorizingRetriever
            ? selected
            : new AuthorizingRetriever(selected, accessor, guard);
    }
}
