using System.Net.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Configuration;

namespace SmartDocs.Reranking.DependencyInjection;

/// <summary>
/// DI registration for the SmartDocs reranking layer (Chapter 9). Wires up the
/// configured <see cref="IReranker"/> and transparently decorates the already
/// registered <see cref="IRetriever"/> with <see cref="RerankingMiddleware"/>
/// so reranking is invisible to the rest of the pipeline.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the reranking stack and decorates the existing
    /// <see cref="IRetriever"/> with <see cref="RerankingMiddleware"/>.
    /// <para>
    /// Call this <strong>after</strong> an <see cref="IRetriever"/> has already
    /// been registered (e.g. via the retrieval DI extensions): it uses Scrutor's
    /// <c>Decorate</c> to wrap that existing registration, and the call throws if
    /// none is present.
    /// </para>
    /// <para>
    /// The active reranker is selected at resolve time from
    /// <see cref="SmartDocsOptions"/>.<see cref="SmartDocsOptions.Reranking"/>'s
    /// <see cref="RerankingOptions.Mode"/>:
    /// <list type="bullet">
    ///   <item><c>none</c> → <see cref="NoOpReranker"/> (default, A/B control, fallback).</item>
    ///   <item><c>llm</c> → <see cref="LlmRerank"/> over the registered <see cref="IChatClient"/>.</item>
    ///   <item><c>cohere</c> → <see cref="CohereReranker"/> over the named <c>cohere</c> HttpClient + <c>COHERE_API_KEY</c>,
    ///         with the model id from <see cref="CohereRerankerOptions"/> (default <c>rerank-v3.5</c>).</item>
    ///   <item><c>onnx</c> → <see cref="OnnxCrossEncoderReranker"/>, requires a registered <see cref="ICrossEncoderModel"/>
    ///         (add <c>SmartDocs.Reranking.Onnx</c> and call <c>AddSmartDocsOnnxCrossEncoder</c>).</item>
    /// </list>
    /// </para>
    /// <para>
    /// <strong>Rerank exactly once.</strong> After this call every consumer of
    /// <see cref="IRetriever"/> gets reranked results. A component that reranks on
    /// its own with <see cref="IReranker"/> (the MCP <c>search_and_rerank</c> tool)
    /// must not also consume the decorated <see cref="IRetriever"/>, or each query
    /// is reranked twice (two hosted calls). The SmartDocs MCP <c>SearchTool</c>
    /// reads the vector store directly for that reason. Calling this method more
    /// than once is safe: an <see cref="IRetriever"/> that is already a
    /// <see cref="RerankingMiddleware"/> is not wrapped again.
    /// </para>
    /// <para>
    /// <strong>Authorize first.</strong> When the container holds an
    /// <see cref="IDisclosureGuard"/> and an <see cref="IRetrievalContextAccessor"/>, a
    /// hosted reranker (<c>cohere</c>, <c>llm</c>: an
    /// <see cref="Authorization.IExternalReranker"/>) is wrapped in an
    /// <see cref="Authorization.AuthorizingReranker"/>, so the candidates cross the
    /// <c>ExternalReranker</c> boundary before their text leaves the process. Without a
    /// guard a hosted reranker is refused: resolving the <see cref="IRetriever"/> throws
    /// <see cref="InvalidOperationException"/>. An in-process reranker (<c>none</c>,
    /// <c>onnx</c>) runs without one, over the inner retriever's already-authorized list.
    /// </para>
    /// </summary>
    /// <param name="services">The DI container being built.</param>
    /// <returns>The same <paramref name="services"/> instance, for chaining.</returns>
    public static IServiceCollection AddSmartDocsReranking(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<NoOpReranker>();
        services.AddSingleton<LlmRerank>();

        services.AddSingleton<IReranker>(sp =>
        {
            var reranking = sp.GetRequiredService<IOptions<SmartDocsOptions>>().Value.Reranking;
            var mode = reranking.Mode;
            return mode switch
            {
                "none" => sp.GetRequiredService<NoOpReranker>(),
                "llm" => sp.GetRequiredService<LlmRerank>(),
                "cohere" => BuildCohereReranker(sp),
                "onnx" => BuildOnnxReranker(sp),
                _ => throw new InvalidOperationException($"Unknown reranking mode: {mode}"),
            };
        });

        services.Decorate<IRetriever>((inner, sp) =>
        {
            if (inner is RerankingMiddleware)
            {
                // Already decorated by an earlier call: never rerank twice.
                return inner;
            }

            var reranking = sp.GetRequiredService<IOptions<SmartDocsOptions>>().Value.Reranking;
            var reranker = sp.GetRequiredService<IReranker>();
            var guard = sp.GetService<IDisclosureGuard>();
            if (reranker is Authorization.IExternalReranker && guard is null)
            {
                // Fail closed: candidate text would leave the process without crossing the
                // ExternalReranker boundary.
                throw new InvalidOperationException(
                    $"The reranker '{reranker.Implementation}' sends candidate text out of the process, and no " +
                    $"{nameof(IDisclosureGuard)} is registered to authorize it first. Register the guard " +
                    "(AddSmartDocsDisclosureGuard) and an IRetrievalContextAccessor, or use an in-process reranker.");
            }
            return new RerankingMiddleware(
                inner,
                reranker,
                reranking.CandidateCount,
                reranking.MinScore,
                guard is null ? null : sp.GetRequiredService<IRetrievalContextAccessor>(),
                guard);
        });

        return services;
    }

    private static CohereReranker BuildCohereReranker(IServiceProvider sp)
    {
        var httpClient = sp.GetRequiredService<IHttpClientFactory>().CreateClient("cohere");
        var apiKey = Environment.GetEnvironmentVariable("COHERE_API_KEY");
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException(
                "Reranking mode 'cohere' requires the COHERE_API_KEY environment variable to be set.");
        }
        var options = sp.GetService<IOptions<CohereRerankerOptions>>()?.Value ?? new CohereRerankerOptions();
        return new CohereReranker(httpClient, apiKey, options);
    }

    private static OnnxCrossEncoderReranker BuildOnnxReranker(IServiceProvider sp)
    {
        var model = sp.GetService<ICrossEncoderModel>()
            ?? throw new InvalidOperationException(
                "Reranking mode 'onnx' requires an ICrossEncoderModel registration. " +
                "Reference the SmartDocs.Reranking.Onnx adapter and call " +
                "AddSmartDocsOnnxCrossEncoder(onnxModelPath, sentencePieceModelPath).");
        return new OnnxCrossEncoderReranker(model);
    }
}
