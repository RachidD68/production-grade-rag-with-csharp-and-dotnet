using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;

namespace SmartDocs.Ingestion.Embeddings;

/// <summary>
/// Default <see cref="IEmbeddingService"/> implementation. Wraps an
/// <see cref="IEmbeddingGenerator{TInput, TEmbedding}"/> from
/// Microsoft.Extensions.AI and adds the SmartDocs domain concerns:
/// model-name capture on every <see cref="EmbeddedChunk"/> and a
/// streaming <see cref="EmbedAsync(IAsyncEnumerable{DocumentChunk}, CancellationToken)"/>
/// overload that sends <see cref="BatchSize"/> chunks per provider call (the
/// parallel, rate-limited, retrying variant for bulk ingestion lives in
/// <see cref="BatchEmbeddingPipeline"/>).
/// </summary>
public sealed partial class EmbeddingService : IEmbeddingService
{
    private readonly IEmbeddingGenerator<string, Embedding<float>> _generator;
    private readonly EmbeddingPrompt _prompt;
    private readonly ILogger<EmbeddingService> _logger;

    /// <summary>Create the service over an <see cref="IEmbeddingGenerator{TInput,TEmbedding}"/>.</summary>
    /// <param name="generator">The underlying Microsoft.Extensions.AI generator.</param>
    /// <param name="embeddingModel">The embedding-model identifier captured on every vector.</param>
    /// <param name="dimensions">The dimensionality of the produced vectors.</param>
    /// <param name="logger">Diagnostics logger.</param>
    /// <param name="prompt">
    /// The per-model task-instruction prefix scheme. Defaults to
    /// <see cref="EmbeddingPrompt.None"/> (correct for OpenAI / Azure OpenAI, which are
    /// trained without prefixes). Supply <see cref="EmbeddingPrompt.Nomic"/> /
    /// <see cref="EmbeddingPrompt.Mxbai"/> when the model expects task prefixes.
    /// </param>
    /// <param name="batchSize">
    /// How many chunks the streaming overload sends per provider call. Defaults to
    /// <see cref="DefaultBatchSize"/> (64).
    /// </param>
    public EmbeddingService(
        IEmbeddingGenerator<string, Embedding<float>> generator,
        string embeddingModel,
        int dimensions,
        ILogger<EmbeddingService> logger,
        EmbeddingPrompt? prompt = null,
        int batchSize = DefaultBatchSize)
    {
        ArgumentNullException.ThrowIfNull(generator);
        ArgumentException.ThrowIfNullOrWhiteSpace(embeddingModel);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(dimensions);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);

        _generator = generator;
        EmbeddingModel = embeddingModel;
        Dimensions = dimensions;
        _logger = logger;
        _prompt = prompt ?? EmbeddingPrompt.None;
        BatchSize = batchSize;
    }

    /// <summary>The default number of chunks sent per provider call by the streaming overload.</summary>
    public const int DefaultBatchSize = 64;

    /// <summary>The number of chunks sent per provider call by the streaming overload.</summary>
    public int BatchSize { get; }

    /// <inheritdoc />
    public string EmbeddingModel { get; }

    /// <inheritdoc />
    public int Dimensions { get; }

    /// <inheritdoc />
    public async Task<EmbeddedChunk> EmbedAsync(DocumentChunk chunk, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        var generated = await _generator.GenerateAsync(
            [_prompt.Apply(chunk.Text, EmbeddingTaskType.Document)],
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return new EmbeddedChunk(chunk, generated[0].Vector, EmbeddingModel);
    }

    /// <inheritdoc />
    public async Task<ReadOnlyMemory<float>> EmbedQueryAsync(
        string query, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        var generated = await _generator.GenerateAsync(
            [_prompt.Apply(query, EmbeddingTaskType.Query)],
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return generated[0].Vector;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Chunks are buffered into groups of <see cref="BatchSize"/> and each group is
    /// embedded with one <see cref="IEmbeddingGenerator{TInput,TEmbedding}.GenerateAsync"/>
    /// call, so re-ingesting a 200-chunk document costs 4 provider round trips at the
    /// default size instead of 200. Output order matches input order. A group is sent
    /// when it is full or when the source ends, so a slow source delays results by at
    /// most one group. Cancellation is checked between source items and passed to
    /// every provider call.
    /// </remarks>
    public async IAsyncEnumerable<EmbeddedChunk> EmbedAsync(
        IAsyncEnumerable<DocumentChunk> chunks,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        var batch = new List<DocumentChunk>(BatchSize);
        await foreach (var chunk in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            ArgumentNullException.ThrowIfNull(chunk);
            batch.Add(chunk);
            if (batch.Count < BatchSize)
            {
                continue;
            }

            foreach (var embedded in await EmbedBatchAsync(batch, cancellationToken).ConfigureAwait(false))
            {
                yield return embedded;
            }

            batch.Clear();
        }

        if (batch.Count > 0)
        {
            foreach (var embedded in await EmbedBatchAsync(batch, cancellationToken).ConfigureAwait(false))
            {
                yield return embedded;
            }
        }
    }

    private async Task<EmbeddedChunk[]> EmbedBatchAsync(
        List<DocumentChunk> batch, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var inputs = new string[batch.Count];
        for (var i = 0; i < batch.Count; i++)
        {
            inputs[i] = _prompt.Apply(batch[i].Text, EmbeddingTaskType.Document);
        }

        var generated = await _generator.GenerateAsync(inputs, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (generated.Count != batch.Count)
        {
            throw new InvalidOperationException(
                $"The embedding generator returned {generated.Count} vectors for {batch.Count} inputs.");
        }

        Log.EmbeddedBatch(_logger, batch.Count, EmbeddingModel);

        var result = new EmbeddedChunk[batch.Count];
        for (var i = 0; i < batch.Count; i++)
        {
            result[i] = new EmbeddedChunk(batch[i], generated[i].Vector, EmbeddingModel);
        }

        return result;
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 1, Level = LogLevel.Debug, Message = "Embedded a batch of {Count} chunks with {Model}")]
        public static partial void EmbeddedBatch(ILogger logger, int count, string model);
    }
}
