using osu.Game.Audio;
using osu.Game.Beatmaps;
using osu.Game.Rulesets.Taiko;
using osu.Game.Rulesets.Taiko.Objects;
using TaikoMapper.Beatmap.Difficulty;
using TaikoMapper.Domain.Chart;
using TaikoMapper.Domain.Timing;

namespace TaikoMapper.Beatmap.Conversion;

/// <summary>
/// The inverse of <see cref="TaikoBeatmapBuilder"/>: reads an osu! beatmap back into a
/// <see cref="TaikoChart"/>. Timing comes from the uninherited timing points. The objects are read
/// as osu!'s taiko converter turns them into what the game plays: each circle a note whose color and
/// finisher come from its hit samples (clap/whistle ⇒ kat, finish ⇒ strong), each slider a drum
/// roll, each spinner a swell, with the durations the game gives them.
/// </summary>
public static class TaikoChartExtractor
{
    public static TaikoChart Extract(IBeatmap beatmap)
    {
        ArgumentNullException.ThrowIfNull(beatmap);

        var segments = new List<TimingSegment>();
        foreach (var timing in beatmap.ControlPointInfo.TimingPoints)
        {
            if (timing.BeatLength <= 0 || !double.IsFinite(timing.BeatLength))
                continue;
            segments.Add(new TimingSegment(timing.Time, 60_000.0 / timing.BeatLength, timing.TimeSignature.Numerator));
        }

        if (segments.Count == 0)
            segments.Add(new TimingSegment(0.0, 120.0));

        var playable = new HeadlessWorkingBeatmap(beatmap).GetPlayableBeatmap(new TaikoRuleset().RulesetInfo);
        var notes = new List<NoteEvent>();
        var rolls = new List<RollEvent>();
        foreach (var hitObject in playable.HitObjects)
        {
            switch (hitObject)
            {
                case Hit:
                    var color = HasRimSample(hitObject.Samples) ? TaikoColor.Kat : TaikoColor.Don;
                    notes.Add(new NoteEvent(hitObject.StartTime, color, HasFinishSample(hitObject.Samples)));
                    break;
                case DrumRoll roll:
                    rolls.Add(new RollEvent(roll.StartTime, roll.EndTime, RollKind.DrumRoll, HasFinishSample(roll.Samples)));
                    break;
                case Swell swell:
                    rolls.Add(new RollEvent(swell.StartTime, swell.EndTime, RollKind.Swell));
                    break;
            }
        }

        notes.Sort((a, b) => a.TimeMs.CompareTo(b.TimeMs));
        rolls.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
        return new TaikoChart(segments, notes, rolls);
    }

    private static bool HasRimSample(IList<HitSampleInfo> samples)
    {
        foreach (var sample in samples)
            if (sample.Name is HitSampleInfo.HIT_CLAP or HitSampleInfo.HIT_WHISTLE)
                return true;
        return false;
    }

    private static bool HasFinishSample(IList<HitSampleInfo> samples)
    {
        foreach (var sample in samples)
            if (sample.Name == HitSampleInfo.HIT_FINISH)
                return true;
        return false;
    }
}
