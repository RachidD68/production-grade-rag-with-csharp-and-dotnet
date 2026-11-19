namespace SmartDocs.Reranking.Authorization;

/// <summary>
/// Marker for a reranker whose candidate text leaves the process (a hosted API, a chat
/// model). <see cref="RerankingMiddleware"/> puts an <see cref="AuthorizingReranker"/> in
/// front of every such reranker; in-process rerankers are not marked. Reference type, not printed.
/// </summary>
public interface IExternalReranker : IReranker;
