using System.ClientModel;
using System.Net;
using Microsoft.Extensions.AI;

namespace SmartDocs.Performance.Routing;

/// <summary>
/// An <see cref="IChatClient"/> that routes to a provisioned-throughput (PTU)
/// backend until it saturates, then overflows to a pay-as-you-go (PAYG) backend
/// (Ch 21 capacity routing). PTU capacity is prepaid and effectively free at the
/// margin, so you want every request you can fit to land there; once the PTU
/// deployment is at its concurrency ceiling, spilling the overflow to PAYG keeps
/// latency bounded instead of queueing.
/// <para>
/// Two signals trigger the overflow:
/// <list type="bullet">
///   <item><description>
///     A local one: the count of in-flight PTU calls in this process. When it
///     reaches <see cref="QueueDepthThreshold"/> a new call goes straight to PAYG.
///     The counter is per process, so with N instances the PTU sees up to
///     N × threshold concurrent calls; size the threshold accordingly.
///   </description></item>
///   <item><description>
///     The authoritative one: the PTU deployment itself answering HTTP 429 when its
///     provisioned throughput is used up. The same request is then replayed once on
///     PAYG (counted in <see cref="PaygSpillovers"/>). Other errors are not replayed:
///     a 400 or a 500 is not a capacity signal and would only fail again at PAYG
///     prices.
///   </description></item>
/// </list>
/// </para>
/// <para>
/// Streaming is implemented too (<see cref="GetStreamingResponseAsync"/>). A
/// streamed call spills over only when the 429 arrives before the first update;
/// once PTU has started answering, a later failure is surfaced, never spliced
/// onto a second answer from PAYG.
/// </para>
/// </summary>
public sealed class MultiBackendChatClient : IChatClient
{
    private readonly IChatClient _ptu;
    private readonly IChatClient _payg;
    private readonly Func<Exception, bool> _isThrottled;
    private int _ptuInFlight;
    private long _paygSpillovers;

    /// <summary>The in-flight PTU call count at or above which new calls overflow to PAYG.</summary>
    public int QueueDepthThreshold { get; }

    /// <summary>Create a router over a PTU and a PAYG backend.</summary>
    /// <param name="ptuClient">The provisioned-throughput backend (preferred while it has headroom).</param>
    /// <param name="paygClient">The pay-as-you-go overflow backend.</param>
    /// <param name="queueDepthThreshold">Max concurrent PTU calls (in this process) before overflow. Must be positive.</param>
    /// <param name="isThrottled">
    /// Decides whether an exception from the PTU backend means "throttled, try PAYG".
    /// Defaults to <see cref="IsThrottlingException"/> (HTTP 429 from
    /// <see cref="HttpRequestException"/> or <see cref="ClientResultException"/>).
    /// </param>
    public MultiBackendChatClient(
        IChatClient ptuClient,
        IChatClient paygClient,
        int queueDepthThreshold = 4,
        Func<Exception, bool>? isThrottled = null)
    {
        ArgumentNullException.ThrowIfNull(ptuClient);
        ArgumentNullException.ThrowIfNull(paygClient);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(queueDepthThreshold);
        _ptu = ptuClient;
        _payg = paygClient;
        _isThrottled = isThrottled ?? IsThrottlingException;
        QueueDepthThreshold = queueDepthThreshold;
    }

    /// <summary>The number of PTU calls currently in flight. Exposed for tests and metrics.</summary>
    public int PtuInFlight => Volatile.Read(ref _ptuInFlight);

    /// <summary>How many calls the PTU backend throttled and PAYG then served. Exposed for tests and metrics.</summary>
    public long PaygSpillovers => Interlocked.Read(ref _paygSpillovers);

    /// <summary>
    /// The default throttling test: <see langword="true"/> when
    /// <paramref name="exception"/>, or any exception in its inner chain, is an
    /// <see cref="HttpRequestException"/> with status 429 or a
    /// <see cref="ClientResultException"/> (the OpenAI .NET SDK's error type) with
    /// status 429.
    /// </summary>
    /// <param name="exception">The exception thrown by the PTU backend.</param>
    /// <returns>Whether the exception signals provider throttling.</returns>
    public static bool IsThrottlingException(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests }:
                case ClientResultException { Status: (int)HttpStatusCode.TooManyRequests }:
                    return true;
                default:
                    break;
            }
        }

        return false;
    }

    /// <inheritdoc />
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        // Materialize once: the request may be sent twice (PTU, then PAYG on a 429).
        var request = messages as IReadOnlyCollection<ChatMessage> ?? [.. messages];

        // Reserve a PTU slot if there is headroom; otherwise overflow to PAYG.
        if (TryEnterPtu())
        {
            try
            {
                return await _ptu.GetResponseAsync(request, options, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ShouldSpill(ex, cancellationToken))
            {
                Interlocked.Increment(ref _paygSpillovers);
            }
            finally
            {
                Interlocked.Decrement(ref _ptuInFlight);
            }
        }

        return await _payg.GetResponseAsync(request, options, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var request = messages as IReadOnlyCollection<ChatMessage> ?? [.. messages];

        if (TryEnterPtu())
        {
            var spill = false;
            try
            {
                var enumerator = _ptu.GetStreamingResponseAsync(request, options, cancellationToken)
                    .GetAsyncEnumerator(cancellationToken);
                await using (enumerator.ConfigureAwait(false))
                {
                    // The first MoveNext is where a throttled request fails; only
                    // that failure is eligible for spillover.
                    bool hasFirst;
                    try
                    {
                        hasFirst = await enumerator.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ShouldSpill(ex, cancellationToken))
                    {
                        Interlocked.Increment(ref _paygSpillovers);
                        spill = true;
                        hasFirst = false;
                    }

                    if (hasFirst)
                    {
                        yield return enumerator.Current;
                        while (await enumerator.MoveNextAsync().ConfigureAwait(false))
                        {
                            yield return enumerator.Current;
                        }
                    }
                }
            }
            finally
            {
                Interlocked.Decrement(ref _ptuInFlight);
            }

            if (!spill)
            {
                yield break;
            }
        }

        await foreach (var update in _payg.GetStreamingResponseAsync(request, options, cancellationToken)
            .ConfigureAwait(false))
        {
            yield return update;
        }
    }

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        return serviceKey is null && serviceType.IsInstanceOfType(this)
            ? this
            : _ptu.GetService(serviceType, serviceKey);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _ptu.Dispose();
        _payg.Dispose();
    }

    private bool ShouldSpill(Exception exception, CancellationToken cancellationToken)
        => !cancellationToken.IsCancellationRequested && _isThrottled(exception);

    // Atomically claim a PTU slot if in-flight count is below the threshold.
    private bool TryEnterPtu()
    {
        while (true)
        {
            var current = Volatile.Read(ref _ptuInFlight);
            if (current >= QueueDepthThreshold)
            {
                return false;
            }
            if (Interlocked.CompareExchange(ref _ptuInFlight, current + 1, current) == current)
            {
                return true;
            }
        }
    }
}
