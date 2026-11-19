using Google.Protobuf;
using Grpc.Core;
using Qdrant.Client;
using Qdrant.Client.Grpc;

namespace SmartDocs.UnitTests.VectorStores;

/// <summary>
/// A scripted Qdrant gRPC server for unit tests. It records every request the real
/// <see cref="QdrantClient"/> sends and answers from a per-method handler, so the
/// adapters can be tested without a live Qdrant. A method with no handler fails the
/// test, which is how a test asserts that a call was <em>not</em> made.
/// </summary>
internal sealed class QdrantFakeGrpc : CallInvoker
{
    private readonly Dictionary<string, Func<IMessage, IMessage>> _handlers = new(StringComparer.Ordinal);

    /// <summary>Every call, in order: the method key (for example <c>Collections/ListAliases</c>) and its request.</summary>
    public List<(string Method, IMessage Request)> Calls { get; } = [];

    /// <summary>A real client over this fake transport.</summary>
    public QdrantClient Client => new(new QdrantGrpcClient(this));

    /// <summary>Answer <paramref name="method"/> (service and method, such as <c>Collections/CollectionExists</c> or <c>Points/Upsert</c>).</summary>
    public QdrantFakeGrpc On(string method, Func<IMessage, IMessage> handler)
    {
        _handlers[method] = handler;
        return this;
    }

    /// <summary>The requests sent to <paramref name="method"/>.</summary>
    public IReadOnlyList<T> Requests<T>(string method) where T : IMessage =>
        [.. Calls.Where(c => c.Method == method).Select(c => (T)c.Request)];

    /// <summary>The method keys called, in order.</summary>
    public IReadOnlyList<string> Methods => [.. Calls.Select(c => c.Method)];

    /// <summary>Script the alias list the server reports.</summary>
    public QdrantFakeGrpc WithAliases(params (string Alias, string Collection)[] aliases) =>
        On("Collections/ListAliases", _ =>
        {
            var response = new ListAliasesResponse();
            response.Aliases.AddRange(aliases.Select(a => new AliasDescription { AliasName = a.Alias, CollectionName = a.Collection }));
            return response;
        });

    /// <summary>Script <c>CollectionExists</c>.</summary>
    public QdrantFakeGrpc WithCollectionExists(Func<string, bool> exists) =>
        On("Collections/CollectionExists", r => new CollectionExistsResponse
        {
            Result = new CollectionExists { Exists = exists(((CollectionExistsRequest)r).CollectionName) },
        });

    /// <summary>A successful collection operation (create, delete, update aliases).</summary>
    public static CollectionOperationResponse Ok() => new() { Result = true };

    /// <summary>A completed point operation (upsert, delete, field index).</summary>
    public static PointsOperationResponse Completed() =>
        new() { Result = new UpdateResult { Status = UpdateStatus.Completed } };

    public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
        Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
    {
        var response = Invoke<TResponse>(Key(method), (IMessage)request);
        return new AsyncUnaryCall<TResponse>(
            Task.FromResult(response),
            Task.FromResult(new Metadata()),
            () => Status.DefaultSuccess,
            () => [],
            () => { });
    }

    public override TResponse BlockingUnaryCall<TRequest, TResponse>(
        Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
        Invoke<TResponse>(Key(method), (IMessage)request);

    public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
        Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
        throw new NotSupportedException($"Streaming call {method.FullName} is not scripted.");

    public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
        Method<TRequest, TResponse> method, string? host, CallOptions options) =>
        throw new NotSupportedException($"Streaming call {method.FullName} is not scripted.");

    public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
        Method<TRequest, TResponse> method, string? host, CallOptions options) =>
        throw new NotSupportedException($"Streaming call {method.FullName} is not scripted.");

    private static string Key<TRequest, TResponse>(Method<TRequest, TResponse> method)
        where TRequest : class
        where TResponse : class =>
        (method.ServiceName.StartsWith("qdrant.", StringComparison.Ordinal) ? method.ServiceName["qdrant.".Length..] : method.ServiceName)
        + "/" + method.Name;

    private TResponse Invoke<TResponse>(string method, IMessage request)
    {
        Calls.Add((method, request));
        return _handlers.TryGetValue(method, out var handler)
            ? (TResponse)handler(request)
            : throw new InvalidOperationException($"Unexpected Qdrant call '{method}': no handler is scripted for it.");
    }
}
