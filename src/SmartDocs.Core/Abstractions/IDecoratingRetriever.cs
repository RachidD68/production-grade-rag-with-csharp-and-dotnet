namespace SmartDocs.Core.Abstractions;

/// <summary>
/// An <see cref="IRetriever"/> that decorates another one (reranking, caching) and adds no
/// results of its own. A composition check walks <see cref="Inner"/> down the chain to the
/// retriever that actually queries an index.
/// </summary>
public interface IDecoratingRetriever : IRetriever
{
    /// <summary>The retriever this one decorates.</summary>
    IRetriever Inner { get; }
}
