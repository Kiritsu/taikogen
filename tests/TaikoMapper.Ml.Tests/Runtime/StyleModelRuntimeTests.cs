using NUnit.Framework;
using TaikoMapper.Ml.Model;
using TaikoMapper.Ml.Runtime;
using TaikoMapper.Ml.Runtime.Weights;
using static TorchSharp.torch;

namespace TaikoMapper.Ml.Tests.Runtime;

public class StyleModelRuntimeTests
{
    private const int Features = 7;
    private const int Authors = 3;
    private const int DModel = 16;
    private const int DHidden = 12; // differs from DModel so swapped dimensions can't pass

    private string _path = null!;

    [SetUp]
    public void SetUp() => _path = Path.Combine(Path.GetTempPath(), $"taiko-runtime-{Guid.NewGuid():N}.dat");

    [TearDown]
    public void TearDown() => File.Delete(_path);

    private TaikoStyleModel SavedModel(int seed = 7)
    {
        manual_seed(seed);
        var model = new TaikoStyleModel(Features, Authors, DModel, DHidden);
        model.eval();
        model.save(_path);
        return model;
    }

    [Test]
    public void Reads_every_weight_torchsharp_saved_exactly()
    {
        using var model = SavedModel();

        var read = StateDictReader.Read(_path);
        var expected = model.state_dict();

        Assert.That(read.Keys, Is.EquivalentTo(expected.Keys));
        foreach (var (name, tensor) in expected)
        {
            Assert.That(read[name].Shape, Is.EqualTo(tensor.shape), name);
            Assert.That(read[name].Values, Is.EqualTo(tensor.data<float>().ToArray()), name);
        }
    }

    [TestCase(1)]  // a learned author's style
    [TestCase(-1)] // the generic style (mean of all authors)
    public void Step_by_step_logits_match_torchsharp(int authorId)
    {
        using var model = SavedModel();
        var runtime = StyleModelRuntime.Load(_path);

        const int length = 64;
        var rng = new Random(3);
        var features = TorchReference.RandomFeatures(length, Features, seed: 5);
        var previous = new long[length];
        previous[0] = model.Bos;
        for (var t = 1; t < length; t++)
            previous[t] = rng.Next(model.Vocab);

        float[] expected;
        using (no_grad())
        using (NewDisposeScope())
        {
            var style = authorId < 0 ? model.GenericStyleVector() : model.StyleVector(authorId);
            var featT = tensor(features.SelectMany(row => row).ToArray()).reshape(1, length, Features);
            var prevT = tensor(previous).reshape(1, length);
            var (logits, _) = model.RunSequenceWithStyle(featT, style, prevT, null);
            expected = logits.data<float>().ToArray();
        }

        var decoder = runtime.CreateDecoder(authorId < 0 ? runtime.GenericStyleVector() : runtime.StyleVector(authorId));
        var actual = new float[length * runtime.Vocab];
        for (var t = 0; t < length; t++)
            decoder.Step(features[t], (int)previous[t], actual.AsSpan(t * runtime.Vocab, runtime.Vocab));

        Assert.That(actual, Is.EqualTo(expected).Within(1e-4f));
    }

    [Test]
    public void Decoding_samples_the_same_tokens_as_the_torchsharp_loop()
    {
        using var model = SavedModel();
        var runtime = StyleModelRuntime.Load(_path);
        var features = TorchReference.RandomFeatures(400, Features, seed: 9);

        var expected = TorchReference.Decode(model, features, authorId: 2, temperature: 0.8, seed: 11);
        var decoder = runtime.CreateDecoder(runtime.StyleVector(2));
        var first = decoder.Decode(features, temperature: 0.8, seed: 11);
        var again = decoder.Decode(features, temperature: 0.8, seed: 11); // a decoder restarts cleanly

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.EqualTo(expected));
            Assert.That(again, Is.EqualTo(first));
            Assert.That(first.Distinct().Count(), Is.GreaterThan(1), "a degenerate sequence would prove nothing");
        });
    }

    [Test]
    public void Decoding_reports_how_likely_the_model_thought_a_rest_was_at_each_tick()
    {
        using var model = SavedModel();
        var runtime = StyleModelRuntime.Load(_path);
        var features = TorchReference.RandomFeatures(200, Features, seed: 4);
        var decoder = runtime.CreateDecoder(runtime.StyleVector(1));

        var rest = new float[features.Length];
        var tokens = decoder.Decode(features, temperature: 0.8, seed: 6, restProbability: rest);

        // Feeding the decoded tokens back gives the same distributions: P(no note) at temperature 1, before any mask.
        var replay = runtime.CreateDecoder(runtime.StyleVector(1));
        var logits = new float[runtime.Vocab];
        var expected = new float[features.Length];
        for (var t = 0; t < features.Length; t++)
        {
            replay.Step(features[t], t == 0 ? runtime.Bos : tokens[t - 1], logits);
            var max = logits.Max();
            expected[t] = MathF.Exp(logits[0] - max) / logits.Sum(l => MathF.Exp(l - max));
        }
        Assert.Multiple(() =>
        {
            Assert.That(rest, Is.EqualTo(expected).Within(1e-5f));
            Assert.That(decoder.Decode(features, temperature: 0.8, seed: 6), Is.EqualTo(tokens), "asking for it changes nothing");
        });
    }

    [Test]
    public void Rejects_weights_that_are_not_a_style_model()
    {
        var tensors = new Dictionary<string, WeightTensor> { ["x"] = new("x", [1], [0f]) };

        Assert.Throws<InvalidDataException>(() => StyleModelWeights.FromStateDict(tensors));
    }

    [Test]
    public void Rejects_a_truncated_file()
    {
        using var model = SavedModel();
        var bytes = File.ReadAllBytes(_path);
        File.WriteAllBytes(_path, bytes[..(bytes.Length / 2)]);

        Assert.Throws<EndOfStreamException>(() => StateDictReader.Read(_path));
    }
}
