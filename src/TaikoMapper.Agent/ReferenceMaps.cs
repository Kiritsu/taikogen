using osu.Game.Beatmaps;
using TaikoMapper.Beatmap.Conversion;
using TaikoMapper.Beatmap.Difficulty;
using TaikoMapper.Beatmap.IO;
using TaikoMapper.Remote;

namespace TaikoMapper.Agent;

/// <summary>
/// Reads the beatmaps sent with a song to analyse, for the analysis page to compare with: osu!'s own decoder reads
/// each, and osu!taiko's own code says what it plays and its official star rating. Only osu!taiko maps: the mapper
/// references no other ruleset, so it can't convert theirs. A map that can't be read is reported with why, not
/// dropped, so the page can say which one. With a model, each readable map also gets what the model thinks of its notes
/// (<see cref="ModelViews"/>).
/// </summary>
public static class ReferenceMaps
{
    private const int TaikoRulesetId = 1;

    /// <param name="view">What a model thinks of a map's notes (null: no model, nothing said).</param>
    /// <remarks>The maps are read side by side: the model reads each tick by tick, a few seconds a map.</remarks>
    public static IReadOnlyList<AnalysisMap> Read(IReadOnlyList<string> paths, Func<IBeatmap, AnalysisModelView?>? view = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var maps = new AnalysisMap[paths.Count];
        Parallel.For(0, paths.Count, index => maps[index] = Read(paths[index], index, view));
        return maps;
    }

    public static AnalysisMap Read(string path, int index, Func<IBeatmap, AnalysisModelView?>? view = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        try
        {
            var beatmap = BeatmapIo.Load(path);
            // osu!'s decoder reads anything, skipping what it doesn't understand: text that isn't a map has no notes.
            if (beatmap.HitObjects.Count == 0)
                return Failed(index, "It has no notes: is it an osu! beatmap?");
            if (beatmap.BeatmapInfo.Ruleset.OnlineID != TaikoRulesetId)
                return Failed(index, "It isn't an osu!taiko map: maps for osu!, osu!catch and osu!mania aren't compared.");

            var chart = TaikoChartExtractor.Extract(beatmap);
            var metadata = beatmap.Metadata;
            return new AnalysisMap(
                index,
                null,
                beatmap.BeatmapInfo.DifficultyName,
                metadata.Author.Username,
                metadata.Artist,
                metadata.Title,
                metadata.AudioFile,
                Math.Round(TaikoDifficulty.StarRating(beatmap), 2),
                [.. chart.Segments.Select(s => new AnalysisSegment(Math.Round(s.StartMs, 2), Math.Round(s.Bpm, 3), s.BeatsPerMeasure))],
                [.. chart.Notes.Select(n => new AnalysisNote(Math.Round(n.TimeMs, 1), n.Color == Domain.Chart.TaikoColor.Kat, n.IsFinisher))],
                [.. chart.Rolls.Select(r => new AnalysisRoll(Math.Round(r.StartMs, 1), Math.Round(r.EndMs, 1), r.Kind == Domain.Chart.RollKind.Swell, r.IsStrong))],
                view?.Invoke(beatmap));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Failed(index, "It couldn't be read as an osu! beatmap.");
        }
    }

    private static AnalysisMap Failed(int index, string problem) => new(index, problem, "", "", "", "", "", 0, [], [], []);
}
