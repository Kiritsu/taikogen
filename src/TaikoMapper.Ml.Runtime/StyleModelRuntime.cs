using TaikoMapper.Ml.Runtime.Weights;

namespace TaikoMapper.Ml.Runtime;

/// <summary>
/// Runs a trained style model in plain C# — the same forward pass as <c>TaikoStyleModel</c>, one tick at a
/// time. Immutable and safe to share between threads; each sequence is decoded by its own
/// <see cref="StyleDecoder"/> (see <see cref="CreateDecoder"/>).
/// </summary>
/// <remarks>
/// The feature projection is folded into the GRU's input weights once, here:
/// <c>W_ih·(W_f·f + b_f + style + tokenEmb) = (W_ih·W_f)·f + W_ih·(b_f + style + tokenEmb)</c>.
/// The second term only depends on the style and the previous token, so the decoder precomputes it per
/// token, and each tick then costs one small [3H × F] product instead of [d × F] plus [3H × d].
/// Mathematically identical; the float rounding differs from TorchSharp's only in the last bits.
/// </remarks>
public sealed class StyleModelRuntime
{
    /// <summary>Number of output tokens (see <see cref="StyleModelWeights.Vocab"/>).</summary>
    public int Vocab => Weights.Vocab;

    /// <summary>"Previous token" fed at the first tick (start of sequence).</summary>
    public int Bos => Weights.Vocab;

    public StyleModelRuntime(StyleModelWeights weights)
    {
        ArgumentNullException.ThrowIfNull(weights);
        Weights = weights;
        FeatureGates = Multiply(weights.GruInput, 3 * weights.DHidden, weights.DModel, weights.FeatureProjection, weights.FeatureCount);
    }

    /// <summary>Loads a <c>model.dat</c> written by TorchSharp.</summary>
    public static StyleModelRuntime Load(string path) => new(StyleModelWeights.Load(path));

    public StyleModelWeights Weights { get; }

    public int FeatureCount => Weights.FeatureCount;
    public int AuthorCount => Weights.AuthorCount;

    /// <summary>W_ih·W_f, [3·DHidden, FeatureCount].</summary>
    internal float[] FeatureGates { get; }

    /// <summary>The learned style of one author ([DModel]).</summary>
    public float[] StyleVector(int authorId)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(authorId);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(authorId, AuthorCount);
        return Weights.AuthorEmbedding.AsSpan(authorId * Weights.DModel, Weights.DModel).ToArray();
    }

    /// <summary>The mean of all author styles ([DModel]) — the generic, author-agnostic style.</summary>
    public float[] GenericStyleVector()
    {
        var d = Weights.DModel;
        var sums = new double[d];
        for (var a = 0; a < AuthorCount; a++)
        {
            var row = Weights.AuthorEmbedding.AsSpan(a * d, d);
            for (var k = 0; k < d; k++)
                sums[k] += row[k];
        }

        var mean = new float[d];
        for (var k = 0; k < d; k++)
            mean[k] = (float)(sums[k] / AuthorCount);
        return mean;
    }

    /// <summary>A decoder for one sequence in the given style ([DModel], e.g. <see cref="StyleVector"/>).</summary>
    public StyleDecoder CreateDecoder(ReadOnlySpan<float> style) => new(this, style);

    /// <summary>[rows, inner] × [inner, cols] → [rows, cols], accumulated in double (runs once per model).</summary>
    private static float[] Multiply(float[] left, int rows, int inner, float[] right, int cols)
    {
        var result = new float[rows * cols];
        for (var i = 0; i < rows; i++)
        {
            for (var j = 0; j < cols; j++)
            {
                var sum = 0.0;
                for (var k = 0; k < inner; k++)
                    sum += (double)left[i * inner + k] * right[k * cols + j];
                result[i * cols + j] = (float)sum;
            }
        }
        return result;
    }
}
