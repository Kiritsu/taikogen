using TaikoMapper.Ml.Model;
using static TorchSharp.torch;

namespace TaikoMapper.Ml.Tests.Runtime;

/// <summary>The TorchSharp decode loop the plain-C# runtime must reproduce (as in <c>StyleGenerator</c>).</summary>
internal static class TorchReference
{
    public static int[] Decode(TaikoStyleModel model, float[][] features, int authorId, double temperature, int seed)
    {
        model.eval();
        var rng = new Random(seed);
        var temp = Math.Max(temperature, 1e-3);
        var featureCount = features[0].Length;
        var tokens = new int[features.Length];

        using var _ = no_grad();
        using var outer = NewDisposeScope();
        var style = authorId < 0 ? model.GenericStyleVector() : model.StyleVector(authorId);

        Tensor? h = null;
        var prev = TaikoStyleModel.Bos;
        for (var t = 0; t < features.Length; t++)
        {
            using var scope = NewDisposeScope();
            using var featT = tensor(features[t]).reshape(1, 1, featureCount);
            using var prevT = tensor([prev]).reshape(1, 1);

            var (logits, hN) = model.RunSequenceWithStyle(featT, style, prevT, h);
            var probs = (logits.reshape(TaikoStyleModel.Vocab) / temp).softmax(0).data<float>().ToArray();

            var token = Sample(probs, rng);
            tokens[t] = token;
            prev = token;

            h?.Dispose();
            h = hN.MoveToOuterDisposeScope();
        }
        h?.Dispose();
        return tokens;
    }

    public static float[][] RandomFeatures(int length, int featureCount, int seed)
    {
        var rng = new Random(seed);
        var rows = new float[length][];
        for (var t = 0; t < length; t++)
        {
            rows[t] = new float[featureCount];
            for (var f = 0; f < featureCount; f++)
                rows[t][f] = rng.NextSingle() * 2f - 1f;
        }
        return rows;
    }

    private static int Sample(float[] probs, Random rng)
    {
        var r = rng.NextDouble();
        var acc = 0.0;
        for (var i = 0; i < probs.Length; i++)
        {
            acc += probs[i];
            if (r <= acc)
                return i;
        }
        return probs.Length - 1;
    }
}
