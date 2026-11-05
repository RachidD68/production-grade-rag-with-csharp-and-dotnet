using MathNet.Numerics.LinearAlgebra;

namespace SmartDocs.Operations;

/// <summary>
/// Drift-Adapter (Ch 22) — learns the orthogonal map between an old embedding
/// model's space and a new model's space from paired vectors (the same texts
/// embedded by both models), and reports how well that map actually fits.
///
/// <para>
/// This is a real <strong>Orthogonal Procrustes</strong> solve. Given <em>N</em>
/// paired vectors — old-model embeddings as the rows of <c>A</c>, new-model
/// embeddings of the same texts as the rows of <c>B</c> — it finds the orthogonal
/// <c>R</c> minimizing <c>‖A·R − B‖_F</c>:
/// </para>
/// <list type="number">
///   <item><description>Form the cross-covariance <c>C = Aᵀ·B</c>.</description></item>
///   <item><description>Take its singular value decomposition <c>C = U·Σ·Vᵀ</c>.</description></item>
///   <item><description>The optimal orthogonal map is <c>R = U·Vᵀ</c> (the closed-form Procrustes solution).</description></item>
/// </list>
/// <para>
/// <strong>Identifiability.</strong> <c>R</c> is only determined on the subspace
/// the training pairs span. With fewer than <c>d</c> independent pairs (or pairs
/// confined to a lower-dimensional subspace) infinitely many rotations fit the
/// training data equally well, and the one the SVD returns says nothing about
/// unseen texts. <see cref="Train"/> therefore refuses a rank-deficient problem and,
/// optionally, fewer than <see cref="MinimumPairsPerDimension"/>·<c>d</c> pairs.
/// In practice use several times <c>d</c> pairs drawn from texts that are
/// <em>not</em> the ones you evaluate on.
/// </para>
/// <para>
/// <strong>Fit quality.</strong> A perfect training fit proves nothing about a
/// real model pair, so <see cref="Train"/> returns a <see cref="DriftAdapterFit"/>
/// for the training pairs, and <see cref="Evaluate"/> computes the same report on
/// held-out pairs. Gate a migration on the held-out numbers (and on held-out
/// retrieval recall against a fully re-embedded index), never on the training ones.
/// </para>
/// <para>
/// <strong>Two directions.</strong> <see cref="Apply"/> maps an old-space vector into
/// the new space (index-side mode: rewrite the stored vectors once, which still
/// means rewriting every vector and rebuilding the ANN graph).
/// <see cref="ApplyInverse"/> maps a new-space vector back into the old space
/// (query-side mode, as in the Drift-Adapter paper: new-model queries probe the
/// existing index unchanged). Because <c>R</c> is orthogonal the two modes rank
/// documents identically under cosine similarity. Both re-normalize their output
/// to unit length, because dot-product equivalence with cosine requires unit
/// vectors (Ch 22 §6).
/// </para>
/// <para>
/// The map is square: it cannot up-project a smaller old space into a larger new
/// one, so a dimension change (e.g. 1536 → 3072) must be handled by re-embedding
/// rather than by this adapter — <see cref="Train"/> guards against mismatched
/// dimensions explicitly.
/// </para>
/// </summary>
public sealed class DriftAdapter
{
    /// <summary>
    /// Relative tolerance on the singular values of <c>C = Aᵀ·B</c>: a singular value
    /// counts towards the effective rank when it exceeds this fraction of the largest
    /// one. Training vectors arrive as <see cref="float"/>, so anything below roughly
    /// single precision is numerical noise rather than signal.
    /// </summary>
    public const double RankTolerance = 1e-6;

    // Stored as a MathNet double matrix so Apply reuses the same linear-algebra
    // kernel the solve used; float<->double conversion happens at the boundary.
    private Matrix<double>? _transform;

    /// <summary>Create an adapter that requires at least one training pair per dimension.</summary>
    public DriftAdapter()
        : this(minimumPairsPerDimension: 1)
    {
    }

    /// <summary>
    /// Create an adapter that requires at least
    /// <paramref name="minimumPairsPerDimension"/>·<c>d</c> training pairs, where
    /// <c>d</c> is the vector dimensionality. One pair per dimension is the
    /// mathematical floor for a fully determined map; several per dimension is the
    /// practical floor for a map that generalizes to unseen texts.
    /// </summary>
    /// <param name="minimumPairsPerDimension">Pairs required per dimension; must be at least 1.</param>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when the value is below 1.</exception>
    public DriftAdapter(int minimumPairsPerDimension)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(minimumPairsPerDimension, 1);
        MinimumPairsPerDimension = minimumPairsPerDimension;
    }

    /// <summary>Training pairs required per dimension before <see cref="Train"/> will solve.</summary>
    public int MinimumPairsPerDimension { get; }

    /// <summary>The fit report of the last successful <see cref="Train"/> call, or <see langword="null"/>.</summary>
    public DriftAdapterFit? TrainingFit { get; private set; }

    /// <summary>
    /// Train the adapter from <em>N</em> pairs of (old-model embedding, new-model
    /// embedding). Both arrays must be the same length and every vector must share
    /// one common dimensionality; the solve is a same-dimension orthogonal map.
    /// </summary>
    /// <param name="oldVectors">Old-model embeddings (rows of <c>A</c>).</param>
    /// <param name="newVectors">New-model embeddings of the same texts (rows of <c>B</c>).</param>
    /// <returns>
    /// The fit on the training pairs themselves (also kept in <see cref="TrainingFit"/>).
    /// This is an optimistic, in-sample number; use <see cref="Evaluate"/> on held-out
    /// pairs to judge the map.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// Thrown when the arrays are empty, of unequal length, or contain vectors of
    /// differing dimensionality (old≠new dimension is an up-projection a square
    /// map cannot represent); when there are fewer than
    /// <see cref="MinimumPairsPerDimension"/>·<c>d</c> pairs; or when the pairs do
    /// not span all <c>d</c> dimensions (effective rank of <c>Aᵀ·B</c> below <c>d</c>),
    /// which leaves the map unidentified.
    /// </exception>
    public DriftAdapterFit Train(ReadOnlyMemory<float>[] oldVectors, ReadOnlyMemory<float>[] newVectors)
    {
        var (a, b) = ToMatrices(oldVectors, newVectors, expectedDim: null);
        int pairs = a.RowCount;
        int dim = a.ColumnCount;

        long requiredPairs = (long)MinimumPairsPerDimension * dim;
        if (pairs < requiredPairs)
        {
            throw new ArgumentException(
                $"Need at least {requiredPairs} training pairs for {dim}-dimensional vectors " +
                $"({MinimumPairsPerDimension} per dimension); got {pairs}. With too few pairs " +
                "the map is unidentified on the dimensions they do not cover.",
                nameof(oldVectors));
        }

        // C = Aᵀ·B  (cross-covariance), then SVD(C) = U·Σ·Vᵀ, R = U·Vᵀ.
        var c = a.TransposeThisAndMultiply(b);
        var svd = c.Svd(computeVectors: true);

        int rank = EffectiveRank(svd.S);
        if (rank < dim)
        {
            throw new ArgumentException(
                $"The training pairs have effective rank {rank} < {dim}: they span only a " +
                $"{rank}-dimensional subspace, so the map is unidentified outside it. " +
                "Add pairs from more varied texts.",
                nameof(oldVectors));
        }

        // R = U·Vᵀ. MathNet exposes Vᵀ directly as svd.VT.
        _transform = svd.U.Multiply(svd.VT);
        TrainingFit = Measure(a, b, rank);
        return TrainingFit;
    }

    /// <summary>
    /// Measure the trained map on pairs it was <em>not</em> trained on: the same
    /// report as <see cref="Train"/> returns, but out of sample. This is the number
    /// to gate a migration on.
    /// </summary>
    /// <param name="oldVectors">Held-out old-model embeddings.</param>
    /// <param name="newVectors">New-model embeddings of the same held-out texts.</param>
    /// <returns>The held-out fit report. <see cref="DriftAdapterFit.EffectiveRank"/> is the rank of the held-out pairs' <c>Aᵀ·B</c>.</returns>
    /// <exception cref="InvalidOperationException">Thrown if <see cref="Train"/> has not run.</exception>
    /// <exception cref="ArgumentException">Thrown on empty, unequal-length or wrong-dimension input.</exception>
    public DriftAdapterFit Evaluate(ReadOnlyMemory<float>[] oldVectors, ReadOnlyMemory<float>[] newVectors)
    {
        var transform = RequireTransform();
        var (a, b) = ToMatrices(oldVectors, newVectors, expectedDim: transform.RowCount);
        int rank = EffectiveRank(a.TransposeThisAndMultiply(b).Svd(computeVectors: false).S);
        return Measure(a, b, rank);
    }

    /// <summary>
    /// Map a vector from the <em>old</em> model's space into the new model's space and
    /// re-normalize the result to unit length (index-side mode).
    /// </summary>
    /// <param name="queryVector">
    /// The old-model embedding to map into the new model's space — typically a stored
    /// index vector, rewritten once at migration time.
    /// </param>
    /// <returns>The mapped, unit-normalized vector, in the new model's space.</returns>
    /// <exception cref="InvalidOperationException">Thrown if <see cref="Train"/> has not run.</exception>
    /// <exception cref="ArgumentException">Thrown if the vector dimension differs from the trained dimension.</exception>
    public float[] Apply(ReadOnlyMemory<float> queryVector)
    {
        // Rows of A were right-multiplied by R (A·R ≈ B), so a single old vector a
        // maps to aᵀ·R, i.e. the column vector Rᵀ·a.
        var transform = RequireTransform();
        return Normalize(transform.TransposeThisAndMultiply(ToVector(queryVector, transform.RowCount)));
    }

    /// <summary>
    /// Map a vector from the <em>new</em> model's space back into the old model's
    /// space and re-normalize it (query-side mode: embed the query with the new model,
    /// then search the existing old-model index unchanged).
    /// </summary>
    /// <param name="newVector">A new-model embedding, typically a query.</param>
    /// <returns>The mapped, unit-normalized vector, in the old model's space.</returns>
    /// <exception cref="InvalidOperationException">Thrown if <see cref="Train"/> has not run.</exception>
    /// <exception cref="ArgumentException">Thrown if the vector dimension differs from the trained dimension.</exception>
    public float[] ApplyInverse(ReadOnlyMemory<float> newVector)
    {
        // R is orthogonal, so its inverse is Rᵀ: b ↦ bᵀ·Rᵀ, i.e. the column vector R·b.
        var transform = RequireTransform();
        return Normalize(transform.Multiply(ToVector(newVector, transform.RowCount)));
    }

    private Matrix<double> RequireTransform() =>
        _transform ?? throw new InvalidOperationException("Train(...) must be called first.");

    private static (Matrix<double> A, Matrix<double> B) ToMatrices(
        ReadOnlyMemory<float>[] oldVectors,
        ReadOnlyMemory<float>[] newVectors,
        int? expectedDim)
    {
        ArgumentNullException.ThrowIfNull(oldVectors);
        ArgumentNullException.ThrowIfNull(newVectors);
        if (oldVectors.Length == 0 || oldVectors.Length != newVectors.Length)
        {
            throw new ArgumentException("Need a non-zero, equal number of old and new vectors.");
        }

        int dim = expectedDim ?? oldVectors[0].Length;
        if (dim == 0)
        {
            throw new ArgumentException("Vectors must be non-empty.", nameof(oldVectors));
        }

        // Every paired vector must share the one map dimension. A differing
        // old/new dimension is an up-/down-projection the orthogonal map cannot
        // represent — re-embed instead (Ch 22 §6).
        var a = Matrix<double>.Build.Dense(oldVectors.Length, dim);
        var b = Matrix<double>.Build.Dense(newVectors.Length, dim);
        for (int row = 0; row < oldVectors.Length; row++)
        {
            var oldSpan = oldVectors[row].Span;
            var newSpan = newVectors[row].Span;
            if (oldSpan.Length != dim || newSpan.Length != dim)
            {
                throw new ArgumentException(
                    $"All vectors must share dimension {dim}; the Procrustes map " +
                    "cannot change dimensionality (a dimension change requires full re-embedding).");
            }

            for (int col = 0; col < dim; col++)
            {
                a[row, col] = oldSpan[col];
                b[row, col] = newSpan[col];
            }
        }

        return (a, b);
    }

    private static int EffectiveRank(Vector<double> singularValues)
    {
        double max = singularValues.Count == 0 ? 0 : singularValues.AbsoluteMaximum();
        if (max <= 0)
        {
            return 0;
        }

        int rank = 0;
        foreach (var s in singularValues)
        {
            if (s > max * RankTolerance)
            {
                rank++;
            }
        }

        return rank;
    }

    private DriftAdapterFit Measure(Matrix<double> a, Matrix<double> b, int rank)
    {
        var mapped = a.Multiply(_transform!);          // rows: aᵢᵀ·R
        double bNorm = b.FrobeniusNorm();
        double residual = bNorm > 1e-12 ? (mapped - b).FrobeniusNorm() / bNorm : 0;

        double sum = 0;
        double min = double.MaxValue;
        for (int row = 0; row < a.RowCount; row++)
        {
            var m = mapped.Row(row);
            var t = b.Row(row);
            double denom = m.L2Norm() * t.L2Norm();
            double cos = denom > 1e-12 ? m.DotProduct(t) / denom : 0;
            sum += cos;
            min = Math.Min(min, cos);
        }

        return new DriftAdapterFit(a.RowCount, a.ColumnCount, rank, residual, sum / a.RowCount, min);
    }

    private static Vector<double> ToVector(ReadOnlyMemory<float> vector, int expectedDim)
    {
        var src = vector.Span;
        if (src.Length != expectedDim)
        {
            throw new ArgumentException($"Trained transform is {expectedDim}-dim; got {src.Length}-dim vector.");
        }

        var v = Vector<double>.Build.Dense(expectedDim);
        for (int i = 0; i < expectedDim; i++)
        {
            v[i] = src[i];
        }

        return v;
    }

    private static float[] Normalize(Vector<double> v)
    {
        double norm = v.L2Norm();
        double scale = norm > 1e-12 ? 1 / norm : 1;
        var result = new float[v.Count];
        for (int i = 0; i < v.Count; i++)
        {
            result[i] = (float)(v[i] * scale);
        }

        return result;
    }
}

/// <summary>
/// How well a <see cref="DriftAdapter"/>'s orthogonal map <c>R</c> carries old-model
/// vectors onto new-model vectors for a set of pairs (training pairs from
/// <see cref="DriftAdapter.Train"/>, held-out pairs from <see cref="DriftAdapter.Evaluate"/>).
/// </summary>
/// <param name="PairCount">Number of (old, new) pairs measured.</param>
/// <param name="Dimension">Vector dimensionality <c>d</c>.</param>
/// <param name="EffectiveRank">
/// Effective rank of the pairs' cross-covariance <c>Aᵀ·B</c> (singular values above
/// <see cref="DriftAdapter.RankTolerance"/> × the largest). Below <c>d</c> means the
/// pairs do not span the space.
/// </param>
/// <param name="RelativeResidual">
/// <c>‖A·R − B‖_F / ‖B‖_F</c>: 0 for an exact map; for unit vectors, about
/// <c>√(2 − 2·cos)</c> on average.
/// </param>
/// <param name="MeanCosine">Mean cosine between each mapped old vector and its true new vector.</param>
/// <param name="MinCosine">Worst-case cosine over the pairs.</param>
public sealed record DriftAdapterFit(
    int PairCount,
    int Dimension,
    int EffectiveRank,
    double RelativeResidual,
    double MeanCosine,
    double MinCosine);
