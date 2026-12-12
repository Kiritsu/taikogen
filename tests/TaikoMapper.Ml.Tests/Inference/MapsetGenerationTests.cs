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
    private const int DModel = 16;
    private const int DHidden = 16;

    private string _audio = null!;

    [SetUp]
    public void SetUp()
    {
        _audio = Path.Combine(Path.GetTempPath(), $"taiko-mapset-{Guid.NewGuid():N}.wav");
        TestAudio.WriteWav(_audio, TestAudio.ClickTrack(bpm: 130, offsetMs: 300, seconds: 12));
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
    public void Each_difficulty_gets_the_settings_of_its_target()
    {
        var (model, config) = RandomModel(seed: 1);

        var set = new StyleGenerator(FakeRating).GenerateMapset(
            _audio, model, config, -1, [new DifficultyRequest(1.5), new DifficultyRequest(6.0)], new GenerationOptions(Seed: 3));

        Assert.Multiple(() =>
        {
            Assert.That(set[0].Settings, Is.EqualTo(SettingsByStars.For(1.5)));
            Assert.That(set[1].Settings, Is.EqualTo(SettingsByStars.For(6.0)));
            Assert.That(set[1].Settings!.OverallDifficulty, Is.GreaterThan(set[0].Settings!.OverallDifficulty));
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
    public void Each_difficulty_draws_finishers_at_its_models_rate_for_its_target()
    {
        var (model, config) = RandomModel(seed: 8);
        var tuned = config with { FinisherRate = [new(2.0, 0.05f), new(4.0, 20f)] };
        DifficultyRequest[] targets = [new(2.0), new(4.0)];

        var plain = new StyleGenerator(FakeRating).GenerateMapset(_audio, model, config, -1, targets, new GenerationOptions(Seed: 2));
        var rated = new StyleGenerator(FakeRating).GenerateMapset(_audio, model, tuned, -1, targets, new GenerationOptions(Seed: 2));

        static double Finishers(GeneratedDifficulty d) => d.Chart.Notes.Count(n => n.IsFinisher) / (double)Math.Max(1, d.Chart.Notes.Count);
        Assert.Multiple(() =>
        {
            Assert.That(Finishers(plain[0]), Is.GreaterThan(0.0));
            Assert.That(Finishers(rated[0]), Is.LessThan(Finishers(plain[0])), "2★: ×0.05");
            Assert.That(Finishers(rated[1]), Is.GreaterThan(Finishers(plain[1])), "4★: ×20");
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

    [TestCase(0.5)]
    [TestCase(1.0)]
    public void More_bursts_keep_the_share_of_finishers_the_difficulty_has_without_them(double bursts)
    {
        var (model, config) = HalfBeatModel();
        DifficultyRequest[] request = [new(6.0)];
        static double Share(GeneratedDifficulty d) => (double)d.Chart.Notes.Count(n => n.IsFinisher) / d.Chart.Notes.Count;

        var plain = new StyleGenerator(FakeRating).GenerateMapset(_audio, model, config, -1, request, new GenerationOptions(Seed: 3))[0];
        var more = new StyleGenerator(FakeRating).GenerateMapset(_audio, model, config, -1, request, new GenerationOptions(Seed: 3, Bursts: bursts))[0];

        Assert.Multiple(() =>
        {
            Assert.That(Share(plain), Is.GreaterThan(0.1), "precondition: the model plays finishers");
            Assert.That(more.Chart.Notes.Count, Is.GreaterThan(plain.Chart.Notes.Count * 1.2), "precondition: the bursts were filled with small hits");
            Assert.That(Share(more), Is.EqualTo(Share(plain)).Within(0.5 / more.Chart.Notes.Count + 1e-9));
        });
    }

    [TestCase(-1.5)]
    [TestCase(1.01)]
    [TestCase(double.NaN)]
    public void Rejects_a_bursts_setting_out_of_range(double bursts)
    {
        var (model, config) = RandomModel(seed: 3);

        Assert.Throws<ArgumentException>(() =>
            new StyleGenerator(FakeRating).GenerateMapset(_audio, model, config, -1, [new(3.0)], new GenerationOptions(Bursts: bursts)));
    }

    [Test]
    public void Streams_are_no_longer_than_the_target_allows()
    {
        var (model, config) = RandomModel(seed: 8);
        DifficultyRequest[] request = [new(4.0)];
        var limits = StreamLimits.For(4.0);

        var whole = new StyleGenerator(FakeRating).GenerateMapset(_audio, model, config, -1, request, new GenerationOptions(Seed: 1, BreakStreams: false))[0];
        var broken = new StyleGenerator(FakeRating).GenerateMapset(_audio, model, config, -1, request, new GenerationOptions(Seed: 1))[0];

        Assert.Multiple(() =>
        {
            Assert.That(LongestRun(whole.Chart, 0.25), Is.GreaterThan(limits.Quarter), "precondition: the model streams");
            Assert.That(LongestRun(broken.Chart, 0.25), Is.LessThanOrEqualTo(limits.Quarter));
            Assert.That(LongestRun(broken.Chart, 0.5), Is.LessThanOrEqualTo(limits.Half.Longest));
            Assert.That(broken.StarRating, Is.EqualTo(4.0).Within(0.25), "the search makes up for the removed notes");
        });
    }

    /// <summary>The most notes in a row each at most <paramref name="beats"/> after the one before (a roll ends a run).</summary>
    private static int LongestRun(TaikoChart chart, double beats)
    {
        var events = chart.Notes.Select(n => (n.TimeMs, IsNote: true))
            .Concat(chart.Rolls.Select(r => (TimeMs: r.StartMs, IsNote: false)))
            .OrderBy(e => e.TimeMs)
            .ToList();
        int longest = 0, run = 0;
        double? last = null;
        foreach (var (timeMs, isNote) in events)
        {
            if (!isNote)
            {
                run = 0;
                last = null;
                continue;
            }
            var beatMs = chart.Segments.Last(s => s.StartMs <= timeMs + 1e-6 || s == chart.Segments[0]).BeatLengthMs;
            run = last is { } previous && timeMs - previous <= beats * beatMs + 1e-6 ? run + 1 : 1;
            last = timeMs;
            longest = Math.Max(longest, run);
        }
        return longest;
    }

    [Test]
    public void Generated_rolls_are_well_formed()
    {
        // A random head that likes starting rolls: whatever it samples, every roll must come out whole.
        var (model, config) = RandomModel(seed: 6, rollHeavy: true);

        var set = new StyleGenerator(FakeRating).GenerateMapset(_audio, model, config, -1, [new(3.0)], new GenerationOptions(Seed: 2));
        var chart = set[0].Chart;

        Assert.Multiple(() =>
        {
            Assert.That(chart.Rolls, Is.Not.Empty);
            Assert.That(chart.Rolls.All(r => r.EndMs > r.StartMs), Is.True);
            Assert.That(chart.Rolls.Zip(chart.Rolls.Skip(1)).All(p => p.First.EndMs < p.Second.StartMs), Is.True, "rolls don't overlap");
            Assert.That(chart.Notes.Any(n => chart.Rolls.Any(r => n.TimeMs >= r.StartMs && n.TimeMs <= r.EndMs)), Is.False, "no note inside a roll");
        });
    }

    [Test]
    public void No_swell_over_a_song_that_never_rests()
    {
        // A click on every beat: busy throughout. A model that likes swells places drum rolls, never a swell.
        var (model, config) = RandomModel(seed: 6, rollHeavy: true);

        var chart = new StyleGenerator(FakeRating).GenerateMapset(_audio, model, config, -1, [new(3.0)], new GenerationOptions(Seed: 2))[0].Chart;

        Assert.Multiple(() =>
        {
            Assert.That(chart.Rolls.Where(r => r.Kind == RollKind.Swell), Is.Empty);
            Assert.That(chart.Rolls.Where(r => r.Kind == RollKind.DrumRoll), Is.Not.Empty);
        });
    }

    [Test]
    public void Swells_only_fall_where_the_song_rests()
    {
        // Clicks on every beat, but none from 6 to 10 s: a swell may only be in that break, and end before the clicks return.
        var samples = TestAudio.ClickTrack(bpm: 130, offsetMs: 300, seconds: 14);
        Array.Clear(samples, 6 * TestAudio.SampleRate, 4 * TestAudio.SampleRate);
        var audio = Path.Combine(Path.GetTempPath(), $"taiko-break-{Guid.NewGuid():N}.wav");
        TestAudio.WriteWav(audio, samples);
        try
        {
            var (model, config) = RandomModel(seed: 6, rollHeavy: true);

            var chart = new StyleGenerator(FakeRating).GenerateMapset(audio, model, config, -1, [new(3.0)], new GenerationOptions(Seed: 2))[0].Chart;

            var swells = chart.Rolls.Where(r => r.Kind == RollKind.Swell).ToList();
            Assert.Multiple(() =>
            {
                Assert.That(swells, Is.Not.Empty);
                Assert.That(swells.Select(s => s.StartMs), Is.All.GreaterThanOrEqualTo(6000.0));
                Assert.That(swells.Select(s => s.EndMs), Is.All.LessThanOrEqualTo(10000.0));
            });
        }
        finally
        {
            File.Delete(audio);
        }
    }

    [Test]
    public void A_model_trained_before_rolls_still_generates()
    {
        var (model, config) = RandomModel(seed: 7, vocab: TaikoTokens.HitsOnly);

        var set = new StyleGenerator(FakeRating).GenerateMapset(_audio, model, config, -1, [new(3.0)]);

        Assert.Multiple(() =>
        {
            Assert.That(model.Vocab, Is.EqualTo(5));
            Assert.That(set[0].Chart.NoteCount, Is.GreaterThan(0));
            Assert.That(set[0].Chart.Rolls, Is.Empty);
        });
    }

    [Test]
    public void A_config_written_before_rolls_reads_as_five_tokens()
    {
        var json = """{"FeatureCount":3,"TicksPerBeat":48,"DModel":4,"DHidden":4,"Layers":1,"Authors":{"a":0},"FeatureNames":["x","y","z"]}""";

        var config = System.Text.Json.JsonSerializer.Deserialize<ModelConfig>(json)!;

        Assert.That(config.Vocab, Is.EqualTo(TaikoTokens.HitsOnly));
    }

    /// <param name="dense">Bias the head hard against "no note", so nearly every tick gets one.</param>
    /// <param name="vocab">Tokens the head predicts: the full set, or <see cref="TaikoTokens.HitsOnly"/> for a model trained before rolls.</param>
    /// <param name="rollHeavy">Bias the head towards starting and holding rolls.</param>
    /// <summary>
    /// A model that plays every half beat and nothing else, whatever the conditioning: a don or a kat, a third of them big.
    /// Its two hidden units are +1 on the beat or on its half respectively and −1 elsewhere (tanh of a steep step on the
    /// tick-in-beat cosine), so a hit's logit is 10 on a half beat and −10 off it.
    /// </summary>
    private static (StyleModelRuntime Model, ModelConfig Config) HalfBeatModel()
    {
        const int d = 2, h = 2;
        var vocab = TaikoTokens.Count;
        var features = MapFeatureExtractor.FeatureNames.Length;
        var cosine = Array.IndexOf(MapFeatureExtractor.FeatureNames, "tick_in_beat_cos");

        var projection = new float[d * features];
        projection[cosine] = 1f;                 // x0 = cos
        projection[features + cosine] = -1f;     // x1 = −cos
        var gruInput = new float[3 * h * d];     // gates: reset | update | new
        var gruInputBias = new float[3 * h];
        gruInputBias[h] = gruInputBias[h + 1] = -30f; // update gate shut: the state is the new gate
        gruInput[(2 * h) * d] = 1000f;           // n0 = tanh(1000·cos − 995): +1 on the beat only
        gruInput[(2 * h + 1) * d + 1] = 1000f;   // n1 = tanh(−1000·cos − 995): +1 on the half beat only
        gruInputBias[2 * h] = gruInputBias[2 * h + 1] = -995f;

        var head = new float[vocab * h];
        var headBias = Enumerable.Repeat(-30f, vocab).ToArray();
        headBias[(int)TaikoToken.None] = 0f;
        foreach (var (token, bias) in new[] { (TaikoToken.Don, 10f), (TaikoToken.Kat, 10f), (TaikoToken.LargeDon, 9.5f), (TaikoToken.LargeKat, 9.5f) })
        {
            head[(int)token * h] = head[(int)token * h + 1] = 10f;
            headBias[(int)token] = bias;
        }

        var weights = new StyleModelWeights(
            features, d, h, 2,
            projection, new float[d], new float[2 * d], new float[(vocab + 1) * d],
            gruInput, new float[3 * h * h], gruInputBias, new float[3 * h],
            head, headBias);
        var config = new ModelConfig(
            features, MapTokenizer.DefaultTicksPerBeat, d, h, 1,
            new Dictionary<string, int> { ["alice"] = 0, ["bob"] = 1 }, MapFeatureExtractor.FeatureNames) { Vocab = vocab };
        return (new StyleModelRuntime(weights), config);
    }

    private static (StyleModelRuntime Model, ModelConfig Config) RandomModel(int seed, bool dense = false, int vocab = TaikoTokens.Count, bool rollHeavy = false)
    {
        var rng = new Random(seed);
        float[] Uniform(int length, float scale) =>
            [.. Enumerable.Range(0, length).Select(_ => (rng.NextSingle() * 2f - 1f) * scale)];

        var features = MapFeatureExtractor.FeatureNames.Length;
        const int authors = 2;
        var headBias = Uniform(vocab, 0.5f);
        if (dense)
            headBias[(int)TaikoToken.None] = -10f;
        if (rollHeavy)
        {
            headBias[(int)TaikoToken.DrumRoll] = headBias[(int)TaikoToken.Swell] = 2f;
            headBias[(int)TaikoToken.RollHold] = headBias[(int)TaikoToken.SwellHold] = 3f;
        }

        var weights = new StyleModelWeights(
            features, DModel, DHidden, authors,
            Uniform(DModel * features, 0.5f), Uniform(DModel, 0.5f),
            Uniform(authors * DModel, 1f), Uniform((vocab + 1) * DModel, 1f),
            Uniform(3 * DHidden * DModel, 0.25f), Uniform(3 * DHidden * DHidden, 0.25f),
            Uniform(3 * DHidden, 0.25f), Uniform(3 * DHidden, 0.25f),
            Uniform(vocab * DHidden, 0.5f), headBias);

        var config = new ModelConfig(
            features, MapTokenizer.DefaultTicksPerBeat, DModel, DHidden, 1,
            new Dictionary<string, int> { ["alice"] = 0, ["bob"] = 1 }, MapFeatureExtractor.FeatureNames) { Vocab = vocab };
        return (new StyleModelRuntime(weights), config);
    }

}
