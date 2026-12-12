using osu.Game.Beatmaps;
using TaikoMapper.Audio.Decoding;
using TaikoMapper.Audio.Onsets;
using TaikoMapper.Domain.Chart;
using TaikoMapper.Ml.Data;
using TaikoMapper.Ml.Model;
using TaikoMapper.Ml.Representation;
using TaikoMapper.Ml.Runtime;

namespace TaikoMapper.Ml.Evaluation;

/// <summary>
/// What the model thinks of a human map, note by note: it reads the map tick by tick on the map's own timing, fed the
/// map's own previous token at each tick (as in training), and says how likely each token was there given the song and
/// the map so far. Training's class weights are divided out (<see cref="TaikoTokens.ClassWeights"/>), so the
/// probabilities are the model's estimate of a human's, not the skewed odds training's loss teaches.
/// </summary>
/// <remarks>
/// The map is encoded exactly as training encodes one (<see cref="CorpusBuilder"/>): its notes on a grid of its own
/// timing, the song's features on that grid from the same onset envelope, conditioned on its official star rating. It
/// is read in its creator's learned style when the model learned them, else in the generic one.
/// </remarks>
public sealed class MapScorer
{
    private readonly StyleModelRuntime _model;
    private readonly ModelConfig _config;
    private readonly double[] _logWeights;

    public MapScorer(StyleModelRuntime model, ModelConfig config)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(config);
        if (config.FeatureCount != model.FeatureCount)
            throw new InvalidDataException($"The model takes {model.FeatureCount} features but its config says {config.FeatureCount}.");
        _model = model;
        _config = config;
        _logWeights = [.. TaikoTokens.ClassWeights(model.Vocab, config.FillerWeight).Select(w => Math.Log(w))];
    }

    /// <summary>The song's onset envelope, as training computes it; one serves every map of the song.</summary>
    public static OnsetEnvelope Envelope(MonoAudio audio)
    {
        ArgumentNullException.ThrowIfNull(audio);
        return CorpusBuilder.Envelope(audio);
    }

    /// <summary>Reads <paramref name="beatmap"/> (an osu!taiko map) against the song's <paramref name="envelope"/>.</summary>
    public MapScore Score(IBeatmap beatmap, OnsetEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(beatmap);
        ArgumentNullException.ThrowIfNull(envelope);

        var (chart, stars, map, features) = CorpusBuilder.Encode(
            beatmap, envelope, new MapTokenizer(_config.TicksPerBeat), new MapFeatureExtractor());
        var grid = map.Grid();
        var author = _config.Authors.TryGetValue(map.AuthorId, out var authorId) && authorId < _model.AuthorCount
            ? map.AuthorId
            : null;
        var decoder = _model.CreateDecoder(author is null ? _model.GenericStyleVector() : _model.StyleVector(authorId));

        // Which notes and rolls each tick holds, to score them as the pass reaches it.
        var noteTicks = chart.Notes.Select(n => grid.TickOfTime(n.TimeMs)).ToArray();
        var rollTicks = chart.Rolls.Select(r => grid.TickOfTime(r.StartMs)).ToArray();
        var notesAt = noteTicks.Select((tick, i) => (tick, i)).Where(x => x.tick >= 0).ToLookup(x => x.tick, x => x.i);
        var rollsAt = rollTicks.Select((tick, i) => (tick, i)).Where(x => x.tick >= 0).ToLookup(x => x.tick, x => x.i);

        var vocab = _model.Vocab;
        var hasRolls = vocab > TaikoTokens.HitsOnly;
        var notes = new NoteScore?[chart.Notes.Count];
        var rolls = new double?[chart.Rolls.Count];
        var times = new double[map.Length];
        var hit = new float[map.Length];
        Span<float> logits = stackalloc float[vocab];
        var p = new double[vocab];
        var previous = _model.Bos;
        for (var t = 0; t < map.Length; t++)
        {
            decoder.Step(features[t], previous, logits);
            Probabilities(logits, p);
            times[t] = grid.TimeMsOf(t);
            var hitMass = p[(int)TaikoToken.Don] + p[(int)TaikoToken.Kat] + p[(int)TaikoToken.LargeDon] + p[(int)TaikoToken.LargeKat];
            hit[t] = (float)hitMass;

            foreach (var i in notesAt[t])
                notes[i] = ScoreNote(chart.Notes[i], p, hitMass);
            if (hasRolls)
                foreach (var i in rollsAt[t])
                    if (TaikoTokens.IsRollStart(map.Tokens[t])) // the tokenizer leaves out rolls too short to play
                        rolls[i] = chart.Rolls[i].Kind == RollKind.Swell
                            ? p[(int)TaikoToken.Swell]
                            : p[(int)TaikoToken.DrumRoll] + p[(int)TaikoToken.LargeDrumRoll];

            // Fed back as the model was in training; a model trained before rolls never saw them, so it's fed none.
            var token = (int)map.Tokens[t];
            previous = token < vocab ? token : (int)TaikoToken.None;
        }

        return new MapScore(author, stars, notes, rolls, times, hit);
    }

    /// <summary>Softmax of <paramref name="logits"/> with training's class weights divided out.</summary>
    private void Probabilities(ReadOnlySpan<float> logits, double[] p)
    {
        var max = double.NegativeInfinity;
        for (var v = 0; v < p.Length; v++)
            max = Math.Max(max, p[v] = logits[v] - _logWeights[v]);
        var sum = 0.0;
        for (var v = 0; v < p.Length; v++)
            sum += p[v] = Math.Exp(p[v] - max);
        for (var v = 0; v < p.Length; v++)
            p[v] /= sum;
    }

    private static NoteScore ScoreNote(NoteEvent note, double[] p, double hitMass)
    {
        var kat = note.Color == TaikoColor.Kat;
        var small = p[(int)(kat ? TaikoToken.Kat : TaikoToken.Don)];
        var big = p[(int)(kat ? TaikoToken.LargeKat : TaikoToken.LargeDon)];
        var colour = small + big;
        return new NoteScore(
            hitMass,
            hitMass > 0 ? colour / hitMass : 0.5,
            colour > 0 ? (note.IsFinisher ? big : small) / colour : 0.5);
    }
}

/// <summary>
/// What the model thought of a map (<see cref="MapScorer.Score"/>).
/// </summary>
/// <param name="Author">The mapper whose learned style read the map (its creator), or null for the generic style.</param>
/// <param name="Stars">The map's official star rating, which the model was conditioned on.</param>
/// <param name="Notes">For each of the chart's notes, in order (<see cref="TaikoChart.Notes"/>); null for one off the grid.</param>
/// <param name="Rolls">
/// For each of the chart's rolls, in order: how likely a roll of its kind (a drum roll, either size, or a swell) was to
/// start where it starts; null for a roll the tokenizer leaves out (too short to play) or a model without rolls.
/// </param>
/// <param name="TickTimesMs">The time of each tick of the map's grid.</param>
/// <param name="HitProbability">Per tick: how likely a don or kat, small or big, was there.</param>
public sealed record MapScore(
    string? Author,
    double Stars,
    IReadOnlyList<NoteScore?> Notes,
    IReadOnlyList<double?> Rolls,
    IReadOnlyList<double> TickTimesMs,
    IReadOnlyList<float> HitProbability);

/// <summary>What the model thought of one note; the note's own token was <c>Hit × Colour × Size</c> likely.</summary>
/// <param name="Hit">How likely a don or kat, small or big, was on its tick.</param>
/// <param name="Colour">Given a note there, how likely its colour.</param>
/// <param name="Size">Given a note of its colour there, how likely its size (small, or big).</param>
public readonly record struct NoteScore(double Hit, double Colour, double Size);
