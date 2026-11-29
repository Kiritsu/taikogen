using NUnit.Framework;
using TaikoMapper.Domain.Chart;
using TaikoMapper.Ml.Inference;
using TaikoMapper.Ml.Model;
using TaikoMapper.Ml.Representation;
using TaikoMapper.Ml.Runtime;
using TaikoMapper.Ml.Runtime.Weights;

namespace TaikoMapper.Ml.Tests.Inference;

public class MapsetGenerationTests
{
    private const int SampleRate = 44_100;
    private const int DModel = 16;
    private const int DHidden = 16;

    private string _audio = null!;

    [SetUp]
    public void SetUp()
    {
        _audio = Path.Combine(Path.GetTempPath(), $"taiko-mapset-{Guid.NewGuid():N}.wav");
        WriteWav(_audio, ClickTrack(bpm: 130, offsetMs: 300, seconds: 12));
    }

    [TearDown]
    public void TearDown() => File.Delete(_audio);

    /// <summary>Stand-in for the official calculator: denser charts rate higher. Keeps the test fast.</summary>
    private static double FakeRating(TaikoChart chart) => chart.NoteCount / 20.0;

    [Test]
    public void Generates_every_difficulty_on_one_shared_timing()
    {
        var (model, config) = RandomModel(seed: 1);
        var events = new List<GenerationProgress>();

        var set = new StyleGenerator(FakeRating).GenerateMapset(
            _audio, model, config, authorId: 1,
            [new DifficultyRequest(1.5), new DifficultyRequest(4.0, "Hard")],
            new GenerationOptions(Seed: 3), events.Add);

        Assert.Multiple(() =>
        {
            Assert.That(set.Select(d => d.Name), Is.EqualTo(new[] { "Kantan", "Hard" }));
            Assert.That(set.Select(d => d.TargetStars), Is.EqualTo(new[] { 1.5, 4.0 }));
            Assert.That(set[0].Chart.Segments, Is.Not.Empty);
            Assert.That(set[1].Chart.Segments, Is.EqualTo(set[0].Chart.Segments), "one analysis ⇒ one timing");
            Assert.That(set.Select(d => d.StarRating), Is.EqualTo(set.Select(d => FakeRating(d.Chart))));

            Assert.That(events[0].Stage, Is.EqualTo(GenerationStage.Analyzing));
            Assert.That(events.Count(e => e.Stage == GenerationStage.Analyzing), Is.EqualTo(1), "analysed once");
            Assert.That(events.Where(e => e.Stage == GenerationStage.DifficultyDone).Select(e => e.DifficultyName), Is.EqualTo(new[] { "Kantan", "Hard" }));
            Assert.That(events.Where(e => e.Stage == GenerationStage.Attempt).Select(e => e.DifficultyIndex), Is.Ordered);
            Assert.That(events.All(e => e.DifficultyCount == 2));
        });
    }

    [Test]
    public void Decodes_and_rates_each_attempt_once_per_mapset()
    {
        var (model, config) = RandomModel(seed: 4);
        var ratings = 0;
        var attempts = 0;

        var set = new StyleGenerator(chart => { ratings++; return FakeRating(chart); }).GenerateMapset(
            _audio, model, config, -1,
            [new DifficultyRequest(3.0, "A"), new DifficultyRequest(3.0, "B")], // same search twice
            progress: e => attempts += e.Stage == GenerationStage.Attempt ? 1 : 0);

        Assert.Multiple(() =>
        {
            Assert.That(ratings * 2, Is.EqualTo(attempts), "the second difficulty reuses every attempt");
            Assert.That(set[1].Chart, Is.SameAs(set[0].Chart));
        });
    }

    [Test]
    public void Thins_the_easiest_output_when_the_model_cannot_go_low_enough()
    {
        var (model, config) = RandomModel(seed: 5, dense: true);
        var attempts = new List<GenerationProgress>();

        var easy = new StyleGenerator(FakeRating).GenerateMapset(
            _audio, model, config, -1, [new(1.0)], progress: e => { if (e.Stage == GenerationStage.Attempt) attempts.Add(e); })[0];

        Assert.Multiple(() =>
        {
            Assert.That(attempts.Min(a => a.StarRating), Is.LessThan(attempts.Max(a => a.StarRating)));
            Assert.That(attempts.Take(6).Min(a => a.StarRating), Is.GreaterThan(2.0), "precondition: the model alone is far too dense");
            Assert.That(easy.IsThinned, "the search fell back to thinning");
            Assert.That(easy.Conditioning, Is.Zero, "thinning starts from the model's easiest output");
            Assert.That(easy.StarRating, Is.EqualTo(1.0).Within(0.25));
        });
    }

    [Test]
    public void Is_deterministic_for_a_seed()
    {
        var (model, config) = RandomModel(seed: 2);
        var generator = new StyleGenerator(FakeRating);
        DifficultyRequest[] request = [new(3.0)];

        var first = generator.GenerateMapset(_audio, model, config, -1, request, new GenerationOptions(Seed: 9));
        var second = generator.GenerateMapset(_audio, model, config, -1, request, new GenerationOptions(Seed: 9));

        Assert.That(second[0].Chart.Notes, Is.EqualTo(first[0].Chart.Notes));
    }

    [Test]
    public void Rejects_a_config_that_does_not_match_the_model()
    {
        var (model, config) = RandomModel(seed: 3);
        var wrong = config with { FeatureCount = config.FeatureCount + 1 };

        Assert.Throws<InvalidDataException>(() =>
            new StyleGenerator(FakeRating).GenerateMapset(_audio, model, wrong, -1, [new(3.0)]));
    }

    /// <param name="dense">Bias the head hard against "no note", so nearly every tick gets one.</param>
    private static (StyleModelRuntime Model, ModelConfig Config) RandomModel(int seed, bool dense = false)
    {
        var rng = new Random(seed);
        float[] Uniform(int length, float scale) =>
            [.. Enumerable.Range(0, length).Select(_ => (rng.NextSingle() * 2f - 1f) * scale)];

        var features = MapFeatureExtractor.FeatureNames.Length;
        const int authors = 2;
        var headBias = Uniform(StyleModelWeights.Vocab, 0.5f);
        if (dense)
            headBias[(int)TaikoToken.None] = -10f;

        var weights = new StyleModelWeights(
            features, DModel, DHidden, authors,
            Uniform(DModel * features, 0.5f), Uniform(DModel, 0.5f),
            Uniform(authors * DModel, 1f), Uniform((StyleModelWeights.Vocab + 1) * DModel, 1f),
            Uniform(3 * DHidden * DModel, 0.25f), Uniform(3 * DHidden * DHidden, 0.25f),
            Uniform(3 * DHidden, 0.25f), Uniform(3 * DHidden, 0.25f),
            Uniform(StyleModelWeights.Vocab * DHidden, 0.5f), headBias);

        var config = new ModelConfig(
            features, MapTokenizer.DefaultTicksPerBeat, DModel, DHidden, 1,
            new Dictionary<string, int> { ["alice"] = 0, ["bob"] = 1 }, MapFeatureExtractor.FeatureNames);
        return (new StyleModelRuntime(weights), config);
    }

    /// <summary>Short decaying noise bursts on every beat — a broadband transient the onset detector picks up.</summary>
    private static float[] ClickTrack(double bpm, double offsetMs, double seconds)
    {
        var signal = new float[(int)(seconds * SampleRate)];
        var rng = new Random(1234);
        var period = 60.0 / bpm * SampleRate;
        var burst = (int)(0.010 * SampleRate);
        var decay = 0.002 * SampleRate;

        for (var pos = offsetMs / 1000.0 * SampleRate; pos < signal.Length; pos += period)
        {
            var start = (int)Math.Round(pos);
            for (var j = 0; j < burst && start + j < signal.Length; j++)
                signal[start + j] += (float)((rng.NextDouble() * 2.0 - 1.0) * Math.Exp(-j / decay) * 0.8);
        }
        return signal;
    }

    /// <summary>Writes 16-bit mono PCM WAV.</summary>
    private static void WriteWav(string path, float[] samples)
    {
        using var writer = new BinaryWriter(File.Create(path));
        var dataBytes = samples.Length * 2;
        writer.Write("RIFF"u8);
        writer.Write(36 + dataBytes);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((short)1); // PCM
        writer.Write((short)1); // mono
        writer.Write(SampleRate);
        writer.Write(SampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataBytes);
        foreach (var sample in samples)
            writer.Write((short)Math.Clamp(sample * 32767f, -32768f, 32767f));
    }
}
