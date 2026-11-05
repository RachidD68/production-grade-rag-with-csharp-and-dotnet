using SmartDocs.Core.Numerics;

namespace SmartDocs.UnitTests.Performance;

public sealed class CosineKernelTests
{
    [Fact]
    public void Identical_vectors_have_cosine_one()
    {
        float[] v = [1f, 2f, 3f, 4f];
        Assert.Equal(1.0, CosineKernel.Cosine(v, v), precision: 6);
    }

    [Fact]
    public void Orthogonal_vectors_have_cosine_zero()
    {
        float[] a = [1f, 0f];
        float[] b = [0f, 1f];
        Assert.Equal(0.0, CosineKernel.Cosine(a, b), precision: 6);
    }

    [Fact]
    public void Opposite_vectors_have_cosine_minus_one()
    {
        float[] a = [1f, 1f, 1f];
        float[] b = [-1f, -1f, -1f];
        Assert.Equal(-1.0, CosineKernel.Cosine(a, b), precision: 6);
    }

    [Fact]
    public void Known_vectors_match_hand_computed_value()
    {
        // a·b = 1*3 + 2*4 = 11; |a| = sqrt(5); |b| = 5; cos = 11 / (sqrt(5)*5)
        float[] a = [1f, 2f];
        float[] b = [3f, 4f];
        var expected = 11.0 / (Math.Sqrt(5) * 5);
        Assert.Equal(expected, CosineKernel.Cosine(a, b), precision: 9);
    }

    [Fact]
    public void Mismatched_lengths_return_zero()
    {
        Assert.Equal(0.0, CosineKernel.Cosine([1f, 2f, 3f], [1f, 2f]));
    }

    [Fact]
    public void Zero_vector_returns_zero()
    {
        Assert.Equal(0.0, CosineKernel.Cosine([0f, 0f, 0f], [1f, 2f, 3f]));
    }

    [Fact]
    public void Simd_path_agrees_with_scalar_reference_over_a_long_vector()
    {
        // A vector longer than any SIMD width exercises the vectorized loop AND
        // its scalar tail; compare to an independent scalar reference.
        var rng = new Random(42);
        const int n = 1_000; // not a multiple of 8/16, so the tail runs too
        var a = new float[n];
        var b = new float[n];
        for (int i = 0; i < n; i++)
        {
            a[i] = (float)(rng.NextDouble() * 2 - 1);
            b[i] = (float)(rng.NextDouble() * 2 - 1);
        }

        var kernel = CosineKernel.Cosine(a, b);
        var reference = ScalarCosine(a, b);

        Assert.Equal(reference, kernel, precision: 5);
    }

    [Theory]
    [InlineData(1_536, 7)]
    [InlineData(100_003, 11)]
    [InlineData(1_000_001, 13)]
    public void Simd_path_matches_a_double_accumulator_oracle_to_a_tight_tolerance(int n, int seed)
    {
        // Ranking ties are broken in the low digits of the score, so the SIMD
        // fast path must accumulate in double like the scalar path does. A
        // float32 accumulator drifts by ~1e-6 on long, same-signed vectors;
        // a double accumulator only differs from the sequential oracle by the
        // summation order, i.e. ~1e-14. 1e-11 separates the two cleanly.
        var rng = new Random(seed);
        var a = new float[n];
        var b = new float[n];
        for (int i = 0; i < n; i++)
        {
            // Same-signed components: the worst case for float32 accumulation,
            // because the running sums grow without cancelling.
            a[i] = (float)rng.NextDouble();
            b[i] = (float)rng.NextDouble();
        }

        var kernel = CosineKernel.Cosine(a, b);
        var oracle = DoubleProductCosine(a, b);

        Assert.InRange(Math.Abs(kernel - oracle), 0.0, 1e-11);
    }

    [Fact]
    public void Simd_path_and_scalar_tail_lengths_agree_with_oracle()
    {
        // Every length from 1 to 4 SIMD widths exercises the scalar-only path
        // (shorter than one vector), the vector loop, and every tail size.
        var rng = new Random(3);
        for (int n = 1; n <= 64; n++)
        {
            var a = new float[n];
            var b = new float[n];
            for (int i = 0; i < n; i++)
            {
                a[i] = (float)(rng.NextDouble() * 2 - 1);
                b[i] = (float)(rng.NextDouble() * 2 - 1);
            }

            Assert.InRange(Math.Abs(CosineKernel.Cosine(a, b) - DoubleProductCosine(a, b)), 0.0, 1e-12);
        }
    }

    // Oracle with exact products: a float×float product is exact in double
    // (24 + 24 mantissa bits < 53), so only the summation order can differ.
    private static double DoubleProductCosine(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        double dot = 0, ma = 0, mb = 0;
        for (int i = 0; i < a.Length; i++)
        {
            dot += (double)a[i] * b[i];
            ma += (double)a[i] * a[i];
            mb += (double)b[i] * b[i];
        }
        return ma == 0 || mb == 0 ? 0 : dot / (Math.Sqrt(ma) * Math.Sqrt(mb));
    }

    // An independent, deliberately naive scalar implementation used as the oracle.
    private static double ScalarCosine(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        double dot = 0, ma = 0, mb = 0;
        for (int i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            ma += a[i] * a[i];
            mb += b[i] * b[i];
        }
        return ma == 0 || mb == 0 ? 0 : dot / (Math.Sqrt(ma) * Math.Sqrt(mb));
    }
}
