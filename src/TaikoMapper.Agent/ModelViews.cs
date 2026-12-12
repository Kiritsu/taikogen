using osu.Game.Beatmaps;
using TaikoMapper.Audio.Decoding;
using TaikoMapper.Audio.Onsets;
using TaikoMapper.Ml.Evaluation;
using TaikoMapper.Remote;

namespace TaikoMapper.Agent;

/// <summary>
/// What the PC's model thinks of the maps sent with a song to analyse (<see cref="MapScorer"/>), for the analysis page
/// to show against each of their notes.
/// </summary>
public static class ModelViews
{
    /// <summary>
    /// Reads a map with <paramref name="model"/> against <paramref name="audio"/>: null when it can't (a model that doesn't
    /// fit its own config, or a map it fails on), which leaves the rest of the comparison as it is.
    /// </summary>
    public static Func<IBeatmap, AnalysisModelView?> For(MonoAudio audio, LoadedModel model)
    {
        ArgumentNullException.ThrowIfNull(audio);
        ArgumentNullException.ThrowIfNull(model);
        MapScorer scorer;
        try
        {
            scorer = new MapScorer(model.Runtime, model.Config);
        }
        catch (InvalidDataException)
        {
            return _ => null;
        }

        // Only analysed once a map can be read: an FFT of the whole song.
        var envelope = new Lazy<OnsetEnvelope>(() => MapScorer.Envelope(audio));
        return beatmap =>
        {
            try
            {
                return View(scorer.Score(beatmap, envelope.Value), model.Label);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return null;
            }
        };
    }

    /// <summary>The page's view of <paramref name="score"/>: values to three decimals, the expected ticks packed.</summary>
    public static AnalysisModelView View(MapScore score, string model)
    {
        ArgumentNullException.ThrowIfNull(score);
        var ticks = Enumerable.Range(0, score.HitProbability.Count)
            .Where(t => score.HitProbability[t] >= (float)AnalysisModelView.ExpectedFloor)
            .ToList();
        var times = new byte[ticks.Count * sizeof(float)];
        var levels = new byte[ticks.Count];
        for (var i = 0; i < ticks.Count; i++)
        {
            BitConverter.TryWriteBytes(times.AsSpan(i * sizeof(float)), (float)score.TickTimesMs[ticks[i]]);
            levels[i] = (byte)Math.Round(Math.Clamp(score.HitProbability[ticks[i]], 0f, 1f) * 255f);
        }
        if (!BitConverter.IsLittleEndian)
            for (var i = 0; i < times.Length; i += sizeof(float))
                times.AsSpan(i, sizeof(float)).Reverse();

        return new AnalysisModelView(
            model,
            score.Author,
            [.. score.Notes.Select(n => Round(n?.Hit))],
            [.. score.Notes.Select(n => Round(n?.Colour))],
            [.. score.Notes.Select(n => Round(n?.Size))],
            [.. score.Rolls.Select(Round)],
            Convert.ToBase64String(times),
            Convert.ToBase64String(levels));
    }

    private static double? Round(double? value) => value is { } v ? Math.Round(v, 3) : null;
}
