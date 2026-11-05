using System.Numerics;
using System.Runtime.InteropServices;

namespace SmartDocs.Core.Numerics;

/// <summary>
/// The one cosine-similarity implementation the whole solution routes through.
/// Cosine was previously copy-pasted inline into every component that ranks
/// vectors (the in-memory store, MMR, the semantic router, the semantic
/// chunker, the anomaly detector). This kernel is that shared primitive: a
/// hardware-accelerated <see cref="Vector{T}"/> fast path with a scalar
/// fallback, so the hot retrieval loop is SIMD-wide on every machine that
/// supports it and still correct on those that do not. Both paths accumulate
/// in <see cref="double"/>, so they agree to summation-order rounding
/// (~1e-14) and tie-breaking does not depend on the CPU's SIMD support.
/// </summary>
public static class CosineKernel
{
    /// <summary>
    /// Cosine similarity of two equal-length vectors, in <c>[-1, 1]</c>.
    /// Returns <c>0</c> when the lengths differ or either vector is the zero
    /// vector (an undefined cosine), matching the behavior of the inline
    /// implementations this kernel replaced.
    /// </summary>
    /// <param name="a">The first vector.</param>
    /// <param name="b">The second vector. Must be the same length as <paramref name="a"/>.</param>
    public static double Cosine(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != b.Length || a.Length == 0)
        {
            return 0.0;
        }

        double dot = 0, magA = 0, magB = 0;
        int i = 0;

        // SIMD fast path. Each Vector<float> load is widened into two
        // Vector<double> halves and the dot product and both squared
        // magnitudes are accumulated in double lanes, then reduced once at the
        // end. Accumulating in float32 would drift by ~1e-6 on long vectors —
        // exactly the low digits where ranking ties get broken — so the fast
        // path keeps the same double accumulators as the scalar path. A
        // float×float product is exact in double (24 + 24 mantissa bits < 53),
        // so the two paths differ only by summation order (~1e-14).
        // Vector<float>.Count is 8 on AVX2, 16 on AVX-512 — the JIT picks the
        // widest the CPU supports.
        var width = Vector<float>.Count;
        if (Vector.IsHardwareAccelerated && a.Length >= width)
        {
            // Two independent accumulator sets (low and high halves of each
            // widened load) keep the add chains short so the CPU can overlap
            // them; they are combined once after the loop.
            var dotLo = Vector<double>.Zero;
            var dotHi = Vector<double>.Zero;
            var magALo = Vector<double>.Zero;
            var magAHi = Vector<double>.Zero;
            var magBLo = Vector<double>.Zero;
            var magBHi = Vector<double>.Zero;

            ref var aRef = ref MemoryMarshal.GetReference(a);
            ref var bRef = ref MemoryMarshal.GetReference(b);
            for (; i <= a.Length - width; i += width)
            {
                Vector.Widen(Vector.LoadUnsafe(ref aRef, (nuint)i), out var aLo, out var aHi);
                Vector.Widen(Vector.LoadUnsafe(ref bRef, (nuint)i), out var bLo, out var bHi);
                dotLo += aLo * bLo;
                dotHi += aHi * bHi;
                magALo += aLo * aLo;
                magAHi += aHi * aHi;
                magBLo += bLo * bLo;
                magBHi += bHi * bHi;
            }

            dot = Vector.Sum(dotLo + dotHi);
            magA = Vector.Sum(magALo + magAHi);
            magB = Vector.Sum(magBLo + magBHi);
        }

        // Scalar path (no SIMD, or a vector shorter than one SIMD width) and
        // the scalar tail of the SIMD path: widen before multiplying so every
        // product and sum is double.
        for (; i < a.Length; i++)
        {
            double x = a[i];
            double y = b[i];
            dot += x * y;
            magA += x * x;
            magB += y * y;
        }

        return magA <= 0 || magB <= 0 ? 0.0 : dot / (Math.Sqrt(magA) * Math.Sqrt(magB));
    }
}
