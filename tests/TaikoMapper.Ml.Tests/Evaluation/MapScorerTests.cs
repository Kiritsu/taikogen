using NUnit.Framework;
using TaikoMapper.Audio.Decoding;
using TaikoMapper.Beatmap.Conversion;
using TaikoMapper.Domain.Chart;
using TaikoMapper.Domain.Timing;
using TaikoMapper.Ml.Data;
using TaikoMapper.Ml.Evaluation;
using TaikoMapper.Ml.Model;
using TaikoMapper.Ml.Representation;
using TaikoMapper.Ml.Runtime;
using TaikoMapper.Ml.Runtime.Weights;

namespace TaikoMapper.Ml.Tests.Evaluation;

public class MapScorerTests
{
    private const int DModel = 16;
    private const int DHidden = 16;

    private static readonly MonoAudio Song = new(TestAudio.ClickTrack(120, 500, 12), TestAudio.SampleRate);

    // Half beats at 120 BPM from 500 ms, alternating colours, a finisher every bar, then a drum roll.
    private static readonly TaikoChart Chart = new(
        [new TimingSegment(500, 120)],
        [.. Enumerable.Range(0, 30).Select(i => new NoteEvent(500 + i * 250.0, i % 3 == 0 ? TaikoColor.Kat : TaikoColor.Don, i % 8 == 0))],
        [new RollEvent(8500, 9500, RollKind.DrumRoll)]);

    [Test]
    public void Every_note_is_scored_as_a_teacher_forced_pass_with_the_class_weights_divided_out()
    {
        var (model, config) = RandomModel(1);
        var beatmap = Map("alice");
        var envelope = MapScorer.Envelope(Song);

        var score = new MapScorer(model, config).Score(beatmap, envelope);

        // The same pass by hand: the map's own tokens fed back, the probabilities divided by training's class weights.
        var (chart, stars, map, features) = CorpusBuilder.Encode(beatmap, envelope, new MapTokenizer(), new MapFeatureExtractor());
        var grid = map.Grid();
        var weights = TaikoTokens.ClassWeights(model.Vocab, config.FillerWeight);
        var decoder = model.CreateDecoder(model.StyleVector(0));
        var logits = new float[model.Vocab];
        var expected = new double[map.Length][];
        var raw = new double[map.Length];
        var previous = model.Bos;
        for (var t = 0; t < map.Length; t++)
        {
            decoder.Step(features[t], previous, logits);
            var exp = logits.Select(l => Math.Exp(l)).ToArray();
            raw[t] = (exp[1] + exp[2] + exp[3] + exp[4]) / exp.Sum();
            var corrected = exp.Select((e, v) => e / weights[v]).ToArray();
            expected[t] = [.. corrected.Select(c => c / corrected.Sum())];
            previous = (int)map.Tokens[t];
        }

        Assert.Multiple(() =>
        {
            Assert.That(score.Author, Is.EqualTo("alice"));
            Assert.That(score.Stars, Is.EqualTo(stars));
            Assert.That(score.Notes, Has.Count.EqualTo(chart.Notes.Count));
            Assert.That(score.TickTimesMs, Has.Count.EqualTo(map.Length));
            for (var i = 0; i < chart.Notes.Count; i++)
            {
                var note = chart.Notes[i];
                var p = expected[grid.TickOfTime(note.TimeMs)];
                var hit = p[1] + p[2] + p[3] + p[4];
                var colour = note.Color == TaikoColor.Kat ? p[2] + p[4] : p[1] + p[3];
                var own = note.Color == TaikoColor.Kat ? (note.IsFinisher ? p[4] : p[2]) : (note.IsFinisher ? p[3] : p[1]);
                Assert.That(score.Notes[i]!.Value.Hit, Is.EqualTo(hit).Within(1e-6), $"note {i}");
                Assert.That(score.Notes[i]!.Value.Colour, Is.EqualTo(colour / hit).Within(1e-6), $"note {i}");
                Assert.That(score.Notes[i]!.Value.Size, Is.EqualTo(own / colour).Within(1e-6), $"note {i}");
            }
            for (var t = 0; t < map.Length; t++)
                Assert.That(score.HitProbability[t], Is.EqualTo(expected[t][1] + expected[t][2] + expected[t][3] + expected[t][4]).Within(1e-5), $"tick {t}");
            Assert.That(Enumerable.Range(0, map.Length).All(t => score.HitProbability[t] < raw[t]), Is.True,
                "an empty tick weighed less in training: the model's raw odds overstate a note");
            Assert.That(score.Rolls, Has.Count.EqualTo(1));
            Assert.That(score.Rolls[0], Is.EqualTo(expected[grid.TickOfTime(8500)][(int)TaikoToken.DrumRoll] + expected[grid.TickOfTime(8500)][(int)TaikoToken.LargeDrumRoll]).Within(1e-6));
        });
    }

    [Test]
    public void A_mapper_the_model_never_learned_is_read_in_the_generic_style()
    {
        var (model, config) = RandomModel(2);
        var envelope = MapScorer.Envelope(Song);
        var scorer = new MapScorer(model, config);

        var learned = scorer.Score(Map("bob"), envelope);
        var unknown = scorer.Score(Map("carol"), envelope);

        Assert.Multiple(() =>
        {
            Assert.That(learned.Author, Is.EqualTo("bob"));
            Assert.That(unknown.Author, Is.Null);
            Assert.That(unknown.Notes.Select(n => n!.Value.Hit), Is.Not.EqualTo(learned.Notes.Select(n => n!.Value.Hit)));
            Assert.That(unknown.HitProbability, Has.All.InRange(0f, 1f));
        });
    }

    [Test]
    public void A_model_trained_before_rolls_scores_the_notes_and_says_nothing_of_the_rolls()
    {
        var (model, config) = RandomModel(3, TaikoTokens.HitsOnly);

        var score = new MapScorer(model, config).Score(Map("alice"), MapScorer.Envelope(Song));

        Assert.Multiple(() =>
        {
            Assert.That(score.Rolls, Is.EqualTo(new double?[] { null }));
            Assert.That(score.Notes.Select(n => n!.Value.Hit), Has.All.InRange(0.0, 1.0));
            Assert.That(score.Notes.Select(n => n!.Value.Colour), Has.All.InRange(0.0, 1.0));
            Assert.That(score.Notes.Select(n => n!.Value.Size), Has.All.InRange(0.0, 1.0));
        });
    }

    private static osu.Game.Beatmaps.Beatmap Map(string creator) =>
        TaikoBeatmapBuilder.Build(Chart, new MapsetMetadata("Song", "Band", creator), "audio.wav", "Oni");

    private static (StyleModelRuntime Model, ModelConfig Config) RandomModel(int seed, int vocab = TaikoTokens.Count)
    {
        var rng = new Random(seed);
        float[] Uniform(int length, float scale) =>
            [.. Enumerable.Range(0, length).Select(_ => (rng.NextSingle() * 2f - 1f) * scale)];

        var features = MapFeatureExtractor.FeatureNames.Length;
        const int authors = 2;
        var weights = new StyleModelWeights(
            features, DModel, DHidden, authors,
            Uniform(DModel * features, 0.5f), Uniform(DModel, 0.5f),
            Uniform(authors * DModel, 1f), Uniform((vocab + 1) * DModel, 1f),
            Uniform(3 * DHidden * DModel, 0.25f), Uniform(3 * DHidden * DHidden, 0.25f),
            Uniform(3 * DHidden, 0.25f), Uniform(3 * DHidden, 0.25f),
            Uniform(vocab * DHidden, 0.5f), Uniform(vocab, 0.5f));
        var config = new ModelConfig(
            features, MapTokenizer.DefaultTicksPerBeat, DModel, DHidden, 1,
            new Dictionary<string, int> { ["alice"] = 0, ["bob"] = 1 }, MapFeatureExtractor.FeatureNames) { Vocab = vocab };
        return (new StyleModelRuntime(weights), config);
    }
}
