using System.Numerics;
using System.Runtime.InteropServices;

namespace TaikoMapper.Ml.Runtime;

/// <summary>The few dense-algebra kernels the model needs, SIMD-accelerated where the platform allows (incl. WebAssembly).</summary>
internal static class VectorMath
{
    /// <summary><paramref name="output"/>[i] = Σⱼ matrix[i, j]·vector[j], for a row-major matrix [output.Length, vector.Length].</summary>
    public static void MatVec(ReadOnlySpan<float> matrix, ReadOnlySpan<float> vector, Span<float> output)
    {
        var cols = vector.Length;
        for (var i = 0; i < output.Length; i++)
            output[i] = Dot(matrix.Slice(i * cols, cols), vector);
    }

    public static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        var sum = 0f;
        var i = 0;
        if (Vector.IsHardwareAccelerated && a.Length >= Vector<float>.Count)
        {
            var va = MemoryMarshal.Cast<float, Vector<float>>(a);
            var vb = MemoryMarshal.Cast<float, Vector<float>>(b);
            var acc0 = Vector<float>.Zero;
            var acc1 = Vector<float>.Zero;
            var k = 0;
            for (; k + 1 < va.Length; k += 2) // two accumulators hide the add latency
            {
                acc0 += va[k] * vb[k];
                acc1 += va[k + 1] * vb[k + 1];
            }
            if (k < va.Length)
                acc0 += va[k] * vb[k];
            sum = Vector.Sum(acc0 + acc1);
            i = va.Length * Vector<float>.Count;
        }

        for (; i < a.Length; i++)
            sum += a[i] * b[i];
        return sum;
    }

    public static float Sigmoid(float x) => 1f / (1f + MathF.Exp(-x));
}
