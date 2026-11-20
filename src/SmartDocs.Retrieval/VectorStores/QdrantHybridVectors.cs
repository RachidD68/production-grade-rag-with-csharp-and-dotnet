namespace SmartDocs.Retrieval.VectorStores;

/// <summary>
/// The named vectors of a Qdrant hybrid collection: a dense vector (the embedding)
/// and a sparse vector (hashed query-term frequencies, IDF-weighted by Qdrant at query
/// time). <see cref="QdrantVectorStore"/> creates, writes and searches a collection in
/// this layout when given one, and
/// <see cref="Hybrid.QdrantHybridRetriever"/> queries both vectors by these names.
/// </summary>
/// <remarks>
/// Registering the Qdrant hybrid retriever (<c>AddSmartDocsHybridRetriever("qdrant", …)</c>)
/// registers this layout too, so <c>AddSmartDocsQdrantGenerations</c> provisions every
/// generation as a hybrid collection the retriever can read.
/// </remarks>
public sealed record QdrantHybridVectors
{
    /// <param name="denseVectorName">The named dense vector. Default <c>dense</c>.</param>
    /// <param name="sparseVectorName">The named sparse vector. Default <c>sparse</c>.</param>
    /// <exception cref="ArgumentException">A name is blank, or both names are the same.</exception>
    public QdrantHybridVectors(string denseVectorName = "dense", string sparseVectorName = "sparse")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(denseVectorName);
        ArgumentException.ThrowIfNullOrWhiteSpace(sparseVectorName);
        if (string.Equals(denseVectorName, sparseVectorName, StringComparison.Ordinal))
        {
            throw new ArgumentException($"The dense and sparse vectors cannot share the name '{denseVectorName}'.", nameof(sparseVectorName));
        }
        DenseVectorName = denseVectorName;
        SparseVectorName = sparseVectorName;
    }

    /// <summary>The named dense vector.</summary>
    public string DenseVectorName { get; }

    /// <summary>The named sparse vector (created with <c>Modifier.Idf</c>).</summary>
    public string SparseVectorName { get; }
}
