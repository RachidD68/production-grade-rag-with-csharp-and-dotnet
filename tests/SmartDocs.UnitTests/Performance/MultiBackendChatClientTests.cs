using Microsoft.Extensions.AI;
using SmartDocs.Performance.Routing;

namespace SmartDocs.UnitTests.Performance;

public sealed class MultiBackendChatClientTests
{
    [Fact]
    public async Task Routes_to_ptu_while_there_is_headroom()
    {
        var ptu = new LabelChatClient("ptu");
        var payg = new LabelChatClient("payg");
        var router = new MultiBackendChatClient(ptu, payg, queueDepthThreshold: 2);

        var response = await router.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        Assert.Equal("ptu", response.Text);
        Assert.Equal(1, ptu.Calls);
        Assert.Equal(0, payg.Calls);
    }

    [Fact]
    public async Task Overflows_to_payg_once_the_queue_depth_threshold_is_saturated()
    {
        // PTU calls block until released, so we can hold both PTU slots open.
        var ptu = new BlockingChatClient("ptu");
        var payg = new LabelChatClient("payg");
        var router = new MultiBackendChatClient(ptu, payg, queueDepthThreshold: 2);

        // Occupy both PTU slots with two in-flight, not-yet-completed calls.
        var first = router.GetResponseAsync([new ChatMessage(ChatRole.User, "a")]);
        var second = router.GetResponseAsync([new ChatMessage(ChatRole.User, "b")]);
        await ptu.WaitUntilInFlightAsync(2);

        Assert.Equal(2, router.PtuInFlight);

        // A third call with no PTU headroom must take the PAYG overflow path.
        var overflow = await router.GetResponseAsync([new ChatMessage(ChatRole.User, "c")]);
        Assert.Equal("payg", overflow.Text);
        Assert.Equal(1, payg.Calls);

        // Release the held PTU calls and confirm they completed on PTU.
        ptu.ReleaseAll();
        Assert.Equal("ptu", (await first).Text);
        Assert.Equal("ptu", (await second).Text);
        Assert.Equal(0, router.PtuInFlight);
    }

    [Fact]
    public async Task Spills_over_to_payg_when_the_ptu_backend_returns_429()
    {
        // A provisioned deployment at its throughput ceiling answers 429; the
        // request must land on PAYG instead of failing back to the caller.
        var ptu = new ThrowingChatClient(new HttpRequestException(
            "Too Many Requests", inner: null, System.Net.HttpStatusCode.TooManyRequests));
        var payg = new LabelChatClient("payg");
        var router = new MultiBackendChatClient(ptu, payg, queueDepthThreshold: 2);

        var response = await router.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        Assert.Equal("payg", response.Text);
        Assert.Equal(1, ptu.Calls);
        Assert.Equal(1, payg.Calls);
        Assert.Equal(0, router.PtuInFlight);
    }

    [Fact]
    public async Task Streaming_spills_over_to_payg_when_the_ptu_backend_returns_429()
    {
        var ptu = new ThrowingChatClient(new HttpRequestException(
            "Too Many Requests", inner: null, System.Net.HttpStatusCode.TooManyRequests));
        var payg = new LabelChatClient("payg");
        var router = new MultiBackendChatClient(ptu, payg, queueDepthThreshold: 2);

        var text = new System.Text.StringBuilder();
        await foreach (var update in router.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            text.Append(update.Text);
        }

        Assert.Equal("payg", text.ToString());
        Assert.Equal(1, payg.Calls);
        Assert.Equal(0, router.PtuInFlight);
    }

    [Fact]
    public async Task Spills_over_on_an_openai_sdk_429_and_counts_the_spillover()
    {
        // The OpenAI .NET SDK (used for Azure OpenAI) surfaces an HTTP error as a
        // ClientResultException carrying the response status.
        var ptu = new ThrowingChatClient(new System.ClientModel.ClientResultException(
            "Too Many Requests", new StatusOnlyResponse(429)));
        var payg = new LabelChatClient("payg");
        var router = new MultiBackendChatClient(ptu, payg, queueDepthThreshold: 2);

        var response = await router.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        Assert.Equal("payg", response.Text);
        Assert.Equal(1, router.PaygSpillovers);
    }

    [Fact]
    public void Default_throttle_test_looks_through_wrapping_exceptions()
    {
        var wrapped = new InvalidOperationException("wrapped", new HttpRequestException(
            "Too Many Requests", inner: null, System.Net.HttpStatusCode.TooManyRequests));

        Assert.True(MultiBackendChatClient.IsThrottlingException(wrapped));
        Assert.False(MultiBackendChatClient.IsThrottlingException(new System.ClientModel.ClientResultException(
            "Bad Request", new StatusOnlyResponse(400))));
        Assert.False(MultiBackendChatClient.IsThrottlingException(new TimeoutException()));
    }

    [Fact]
    public async Task A_custom_throttle_predicate_is_honoured()
    {
        var ptu = new ThrowingChatClient(new TimeoutException("provider-specific throttle"));
        var payg = new LabelChatClient("payg");
        var router = new MultiBackendChatClient(ptu, payg, queueDepthThreshold: 2,
            isThrottled: ex => ex is TimeoutException);

        var response = await router.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        Assert.Equal("payg", response.Text);
    }

    [Fact]
    public async Task A_cancelled_call_is_not_spilled_over()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var ptu = new ThrowingChatClient(new HttpRequestException(
            "Too Many Requests", inner: null, System.Net.HttpStatusCode.TooManyRequests));
        var payg = new LabelChatClient("payg");
        var router = new MultiBackendChatClient(ptu, payg, queueDepthThreshold: 2);

        await Assert.ThrowsAsync<HttpRequestException>(
            () => router.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: cts.Token));

        Assert.Equal(0, payg.Calls);
    }

    // Minimal PipelineResponse that carries only a status code, so a
    // ClientResultException can be built the way the SDK builds it.
    private sealed class StatusOnlyResponse(int status) : System.ClientModel.Primitives.PipelineResponse
    {
        public override int Status => status;
        public override string ReasonPhrase => string.Empty;
        public override Stream? ContentStream { get; set; }
        public override BinaryData Content => BinaryData.Empty;
        protected override System.ClientModel.Primitives.PipelineResponseHeaders HeadersCore
            => throw new NotSupportedException();
        public override BinaryData BufferContent(CancellationToken cancellationToken = default) => BinaryData.Empty;
        public override ValueTask<BinaryData> BufferContentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(BinaryData.Empty);
        public override void Dispose() { }
    }

    [Fact]
    public async Task Non_throttling_ptu_errors_are_not_spilled_over()
    {
        // A 500 or a bad request is not a capacity signal; replaying it on PAYG
        // would double the spend for a request that will fail again.
        var ptu = new ThrowingChatClient(new HttpRequestException(
            "Internal Server Error", inner: null, System.Net.HttpStatusCode.InternalServerError));
        var payg = new LabelChatClient("payg");
        var router = new MultiBackendChatClient(ptu, payg, queueDepthThreshold: 2);

        await Assert.ThrowsAsync<HttpRequestException>(
            () => router.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]));

        Assert.Equal(0, payg.Calls);
        Assert.Equal(0, router.PtuInFlight);
    }

    private sealed class ThrowingChatClient : IChatClient
    {
        private readonly Exception _error;
        public int Calls { get; private set; }
        public ThrowingChatClient(Exception error) => _error = error;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromException<ChatResponse>(_error);
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Throw();
        }

        private async IAsyncEnumerable<ChatResponseUpdate> Throw()
        {
            await Task.Yield();
            if (_error is not null)
            {
                throw _error;
            }
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose() { }
    }

    private sealed class LabelChatClient : IChatClient
    {
        private readonly string _label;
        public int Calls { get; private set; }
        public LabelChatClient(string label) => _label = label;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, _label)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls++;
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, _label);
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose() { }
    }

    private sealed class BlockingChatClient : IChatClient
    {
        private readonly string _label;
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _inFlight;
        private readonly TaskCompletionSource<int> _reachedTwo = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public BlockingChatClient(string label) => _label = label;

        public Task WaitUntilInFlightAsync(int count)
            => count <= Volatile.Read(ref _inFlight) ? Task.CompletedTask : _reachedTwo.Task;

        public void ReleaseAll() => _release.TrySetResult();

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _inFlight) == 2)
            {
                _reachedTwo.TrySetResult(2);
            }
            await _release.Task.ConfigureAwait(false);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, _label));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose() { }
    }
}
