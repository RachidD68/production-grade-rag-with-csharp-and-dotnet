using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Evaluation;
using SmartDocs.Generation;

namespace SmartDocs.Operations.Compliance;

/// <summary>
/// The hand-off between the request path and the faithfulness judge: a bounded queue of
/// production answers. <see cref="TryOffer"/> never blocks a request; when the queue is
/// full the answer is dropped (and counted), so a slow judge costs samples, never latency.
/// </summary>
public sealed class FaithfulnessSamplingInbox
{
    private readonly Channel<ProductionAnswer> _channel;
    private long _dropped;

    /// <param name="capacity">How many answers may wait for the judge. Default 256.</param>
    public FaithfulnessSamplingInbox(int capacity = 256)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _channel = Channel.CreateBounded<ProductionAnswer>(new BoundedChannelOptions(capacity)
        {
            // With Wait, TryWrite returns false on a full queue instead of blocking.
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
        });
    }

    /// <summary>Answers dropped because the queue was full.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>Queue <paramref name="answer"/> for the sampler; false when the queue is full.</summary>
    public bool TryOffer(ProductionAnswer answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        if (_channel.Writer.TryWrite(answer))
        {
            return true;
        }
        Interlocked.Increment(ref _dropped);
        return false;
    }

    /// <summary>The queued answers, as the hosted service reads them.</summary>
    public IAsyncEnumerable<ProductionAnswer> ReadAllAsync(CancellationToken cancellationToken) => _channel.Reader.ReadAllAsync(cancellationToken);
}

/// <summary>
/// Decorates an <see cref="IRagPipeline"/>: every answered response (one-shot or streamed)
/// with at least one source is offered to the <see cref="FaithfulnessSamplingInbox"/>. The
/// response itself is returned unchanged; the judge runs later, off the request path.
/// </summary>
public sealed class FaithfulnessSamplingPipeline : IRagPipeline
{
    private readonly IRagPipeline _inner;
    private readonly FaithfulnessSamplingInbox _queue;

    /// <param name="inner">The pipeline that answers.</param>
    /// <param name="queue">Where answered responses are offered.</param>
    public FaithfulnessSamplingPipeline(IRagPipeline inner, FaithfulnessSamplingInbox queue)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(queue);
        _inner = inner;
        _queue = queue;
    }

    /// <inheritdoc />
    public async Task<RagResponse> AskAsync(string question, CancellationToken ct = default)
    {
        var response = await _inner.AskAsync(question, ct).ConfigureAwait(false);
        Offer(response.QueryId ?? response.RequestId, question, response.Answer, response.Sources);
        return response;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<RagStreamEvent> AskStreamingAsync(string question, [EnumeratorCancellation] CancellationToken ct = default)
    {
        IReadOnlyList<RetrievalResult> sources = [];
        var answer = new StringBuilder();
        await foreach (var e in _inner.AskStreamingAsync(question, ct).ConfigureAwait(false))
        {
            if (e.Kind == RagStreamEventKind.Sources && e.Sources is { } s)
            {
                sources = s;
            }
            else if (e.Token is { } token)
            {
                answer.Append(token);
            }
            if (e.Kind == RagStreamEventKind.Done)
            {
                Offer(e.QueryId ?? e.RequestId, question, answer.ToString(), sources);
            }
            yield return e;
        }
    }

    private void Offer(string? id, string question, string answer, IReadOnlyList<RetrievalResult> sources)
    {
        if (string.IsNullOrWhiteSpace(answer) || sources.Count == 0)
        {
            return;
        }
        _queue.TryOffer(new ProductionAnswer(id ?? Guid.NewGuid().ToString("N"), question, answer, sources));
    }
}

/// <summary>Writes each faithfulness alert to the log (the metric counts it too).</summary>
public sealed partial class LoggingFaithfulnessAlertSink(ILogger<LoggingFaithfulnessAlertSink>? logger = null) : IFaithfulnessAlertSink
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    /// <inheritdoc />
    public Task AlertAsync(FaithfulnessAlert alert, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(alert);
        LogAlert(_logger, alert.RollingAverage, alert.Threshold, alert.WindowSampleCount);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Faithfulness degraded: rolling average {RollingAverage:F3} is below {Threshold:F3} over {Samples} sample(s). Runbook: docs/runbooks/faithfulness-degraded.md.")]
    private static partial void LogAlert(ILogger logger, double rollingAverage, double threshold, int samples);
}

/// <summary>
/// Hosts the <see cref="ProductionFaithfulnessSampler"/>: reads the
/// <see cref="FaithfulnessSamplingInbox"/> and offers each answer to the sampler, which
/// judges a <see cref="FaithfulnessSamplerOptions.SampleRate"/> share of them and records
/// <c>rag.faithfulness.sample</c>. A judge failure is logged and the answer skipped.
/// </summary>
public sealed partial class FaithfulnessSamplingService(
    FaithfulnessSamplingInbox queue,
    ProductionFaithfulnessSampler sampler,
    ILogger<FaithfulnessSamplingService>? logger = null) : BackgroundService
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var answer in queue.ReadAllAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await sampler.OfferAsync(answer, stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogJudgeFailed(_logger, ex, answer.QueryId);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The faithfulness judge failed on answer {QueryId}; the answer is not sampled.")]
    private static partial void LogJudgeFailed(ILogger logger, Exception exception, string queryId);
}

/// <summary>DI wiring of the production faithfulness sampler.</summary>
public static class FaithfulnessSamplingRegistration
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "SmartDocs:Faithfulness:Sampling";

    /// <summary>
    /// When <c>SmartDocs:Faithfulness:Sampling:Enabled</c> is true, register the queue, the
    /// sampler (<c>SampleRate</c>, <c>Threshold</c>, <c>WindowDays</c>; the chapter defaults
    /// 0.005, 0.82 and 7 when absent), a logging alert sink, and the hosted
    /// <see cref="FaithfulnessSamplingService"/>. The judge is the registered
    /// <see cref="IFaithfulnessJudge"/>, or a <see cref="GenerationEvaluatorJudge"/> over the
    /// registered <see cref="IChatClient"/>. Wrap the answering pipeline with
    /// <see cref="FaithfulnessSamplingPipeline"/> to feed it.
    /// </summary>
    /// <param name="services">The DI service collection.</param>
    /// <param name="configuration">The application configuration.</param>
    /// <returns>Whether sampling is enabled (and so whether the pipeline should be wrapped).</returns>
    public static bool AddFaithfulnessSampling(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection(SectionName);
        if (!section.GetValue("Enabled", false))
        {
            return false;
        }
        var defaults = new FaithfulnessSamplerOptions();
        var options = new FaithfulnessSamplerOptions(
            section.GetValue("SampleRate", defaults.SampleRate),
            section.GetValue("Threshold", defaults.Threshold),
            section.GetValue("WindowDays", defaults.WindowDays));
        if (options.SampleRate is < 0 or > 1 || options.Threshold is < 0 or > 1 || options.WindowDays <= 0)
        {
            throw new InvalidOperationException(
                $"{SectionName}: SampleRate and Threshold must be in [0, 1] and WindowDays positive.");
        }
        services.TryAddSingleton(new FaithfulnessSamplingInbox(section.GetValue("QueueCapacity", 256)));
        services.TryAddSingleton<IFaithfulnessAlertSink>(sp => new LoggingFaithfulnessAlertSink(sp.GetService<ILogger<LoggingFaithfulnessAlertSink>>()));
        services.TryAddSingleton(sp => new ProductionFaithfulnessSampler(
            sp.GetService<IFaithfulnessJudge>() ?? new GenerationEvaluatorJudge(new GenerationEvaluator(sp.GetRequiredService<IChatClient>())),
            sp.GetRequiredService<IFaithfulnessAlertSink>(),
            options,
            sp.GetService<TimeProvider>()));
        services.AddHostedService(sp => new FaithfulnessSamplingService(
            sp.GetRequiredService<FaithfulnessSamplingInbox>(),
            sp.GetRequiredService<ProductionFaithfulnessSampler>(),
            sp.GetService<ILogger<FaithfulnessSamplingService>>()));
        return true;
    }
}
