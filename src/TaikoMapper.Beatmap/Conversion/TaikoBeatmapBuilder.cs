using osu.Game.Audio;
using osu.Game.Beatmaps;
using osu.Game.Beatmaps.ControlPoints;
using osu.Game.Beatmaps.Timing;
using osu.Game.Models;
using osu.Game.Rulesets.Objects;
using osu.Game.Rulesets.Taiko;
using osu.Game.Rulesets.Taiko.Objects;
using TaikoMapper.Domain.Chart;
using OsuBeatmap = osu.Game.Beatmaps.Beatmap;

namespace TaikoMapper.Beatmap.Conversion;

/// <summary>
/// Builds an osu! <see cref="OsuBeatmap"/> from a <see cref="TaikoChart"/>. Timing
/// segments become uninherited <see cref="TimingControlPoint"/>s; notes become
/// taiko <see cref="Hit"/>s, rolls <see cref="DrumRoll"/>s and <see cref="Swell"/>s.
/// </summary>
/// <remarks>
/// Color and finisher are encoded via hit <see cref="HitSampleInfo"/>s, because that is what
/// both the taiko beatmap converter (which the difficulty calculator runs) and the legacy
/// encoder read — not the <c>Hit.Type</c> property. Clap ⇒ rim (kat); finish ⇒ strong.
/// </remarks>
public static class TaikoBeatmapBuilder
{
    public static OsuBeatmap Build(TaikoChart chart, string? title = null, string? audioFilename = null, string? version = null, DifficultySettings? settings = null) =>
        Build(chart, new MapsetMetadata(title ?? "Generated", "TaikoMapper", "TaikoMapper"), audioFilename, version, settings);

    /// <param name="chart">The notes and timing.</param>
    /// <param name="metadata">Song and mapset metadata (title, artist, creator…).</param>
    /// <param name="audioFilename">The audio file's name inside the mapset (the .osu's <c>AudioFilename</c>).</param>
    /// <param name="version">The difficulty name.</param>
    /// <param name="settings">OD, HP and slider multiplier; null is osu!'s defaults (<see cref="DifficultySettings.Default"/>).</param>
    public static OsuBeatmap Build(TaikoChart chart, MapsetMetadata metadata, string? audioFilename, string? version, DifficultySettings? settings = null)
    {
        ArgumentNullException.ThrowIfNull(chart);
        ArgumentNullException.ThrowIfNull(metadata);
        settings ??= DifficultySettings.Default;
        settings.Validate();

        var beatmap = new OsuBeatmap
        {
            BeatmapInfo = new BeatmapInfo
            {
                Ruleset = new TaikoRuleset().RulesetInfo,
                Difficulty = new BeatmapDifficulty
                {
                    OverallDifficulty = (float)settings.OverallDifficulty,
                    DrainRate = (float)settings.DrainRate,
                    SliderMultiplier = settings.SliderMultiplier,
                },
                DifficultyName = version ?? "Auto",
                Metadata = new BeatmapMetadata
                {
                    Title = metadata.Title,
                    Artist = metadata.Artist,
                    Author = new RealmUser { Username = metadata.Creator },
                    Source = metadata.Source,
                    Tags = metadata.Tags,
                },
            },
        };

        if (audioFilename is not null)
            beatmap.Metadata.AudioFile = audioFilename;

        foreach (var segment in chart.Segments)
        {
            beatmap.ControlPointInfo.Add(segment.StartMs, new TimingControlPoint
            {
                BeatLength = segment.BeatLengthMs,
                TimeSignature = new TimeSignature(segment.BeatsPerMeasure),
            });
        }

        var objects = new List<HitObject>(chart.Notes.Count + chart.Rolls.Count);
        foreach (var note in chart.Notes)
            objects.Add(CreateHit(note));
        foreach (var roll in chart.Rolls)
            objects.Add(CreateRoll(roll, beatmap));
        beatmap.HitObjects.AddRange(objects.OrderBy(o => o.StartTime)); // osu! expects them in time order

        return beatmap;
    }

    private static HitObject CreateRoll(RollEvent roll, IBeatmap beatmap)
    {
        var samples = new List<HitSampleInfo> { new(HitSampleInfo.HIT_NORMAL) };
        if (roll.Kind == RollKind.Swell)
            return new Swell { StartTime = roll.StartMs, Duration = roll.DurationMs, Samples = samples };

        if (roll.IsStrong)
            samples.Add(new HitSampleInfo(HitSampleInfo.HIT_FINISH));
        var drumRoll = new DrumRoll { StartTime = roll.StartMs, Duration = roll.DurationMs, Samples = samples };
        // The encoder writes a drum roll as a slider of length duration × velocity, and only the defaults set the
        // velocity (from the timing and slider multiplier): without them the roll is saved with no length.
        drumRoll.ApplyDefaults(beatmap.ControlPointInfo, beatmap.Difficulty);
        return drumRoll;
    }

    private static Hit CreateHit(NoteEvent note)
    {
        var samples = new List<HitSampleInfo> { new(HitSampleInfo.HIT_NORMAL) };

        if (note.Color == TaikoColor.Kat)
            samples.Add(new HitSampleInfo(HitSampleInfo.HIT_CLAP));
        if (note.IsFinisher)
            samples.Add(new HitSampleInfo(HitSampleInfo.HIT_FINISH));

        return new Hit { StartTime = note.TimeMs, Samples = samples };
    }
}
