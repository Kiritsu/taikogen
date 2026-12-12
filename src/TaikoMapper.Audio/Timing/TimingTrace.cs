namespace TaikoMapper.Audio.Timing;

/// <summary>
/// What timing detection weighed and decided, recorded only when one is passed in (the analysis page shows it): the
/// windowed tempo and the regions it split the song into, then for each region how its BPM was refined, where the beat
/// fold put the first beat, how the half-beat vote went and, for a BPM given by hand, the drift tracked window by
/// window. Detection gives exactly the same timing with or without one.
/// </summary>
public sealed class TimingTrace
{
    /// <summary>Tier 2's tempo windows (8 s, every 4 s), in order; none with a BPM given by hand.</summary>
    public List<TempoWindowTrace> TempoWindows { get; } = [];

    /// <summary>The tempo regions the windows split the song into, before those another explains were merged.</summary>
    public List<TempoRegionTrace> RegionsFound { get; } = [];

    /// <summary>Each region timed, in order: one per tempo region (the whole song with a BPM given by hand).</summary>
    public List<RegionTrace> Regions { get; } = [];

    /// <summary>Each tempo ramp tracked through a region, in the order tried, kept or not.</summary>
    public List<RampTrace> Ramps { get; } = [];

    /// <summary>Each short section found at another tempo (<see cref="ShortTempoSections"/>), kept or not.</summary>
    public List<ShortTempoTrace> ShortTempos { get; } = [];

    /// <summary>Each section found on another beat at the same tempo (<see cref="PhaseShifts"/>), kept or not.</summary>
    public List<PhaseShiftTrace> PhaseShifts { get; } = [];
}

/// <summary>A short section at another tempo: its first and last beats, its tempo and how well its beats fit.</summary>
/// <param name="Gain">How much higher its beats sit on the onset function than the region's grid there (z).</param>
/// <param name="Fit">How high its beats sit on the onset function (z).</param>
/// <param name="Accepted">It passed the tests and got its own timing point.</param>
public sealed record ShortTempoTrace(double FromMs, double ToMs, double Bpm, double Gain, double Fit, bool Accepted);

/// <param name="RawBpm">The window's own tempo estimate.</param>
/// <param name="SmoothedBpm">After a median of three windows.</param>
/// <param name="SnappedBpm">After snapping a simple ratio of the song's tempo (½, ⅔, 2…) back to it.</param>
public sealed record TempoWindowTrace(double CenterMs, double RawBpm, double SmoothedBpm, double SnappedBpm);

public sealed record TempoRegionTrace(double StartMs, double EndMs, double Bpm);

/// <param name="FromBpm">The ramp's first timing point's tempo; <paramref name="ToBpm"/> its last's.</param>
/// <param name="Gain">How much higher its beats sit on the onset function than the region's single tempo's (z).</param>
/// <param name="Change">Its tempo change end to end (log ratio).</param>
/// <param name="Accepted">It passed the tests; it was used unless a better ramp took the same region.</param>
public sealed record RampTrace(double FromMs, double ToMs, double FromBpm, double ToBpm, double Gain, double Change, bool Accepted);

/// <summary>A section on another beat at the same tempo: where it starts and ends, how far its beat is from the grid's,
/// how much higher the onset function peaks on its beats than on the grid's, and whether it got its own timing point.</summary>
public sealed record PhaseShiftTrace(double FromMs, double ToMs, double ShiftMs, double Gain, bool Accepted);

/// <param name="PhaseMs">The window's beat phase (where its beats fold strongest, half a beat shift included).</param>
/// <param name="DriftMs">The tracked (smoothed) phase against the last anchor's.</param>
/// <param name="Reanchored">The drift passed the tolerance here, and a new segment starts.</param>
public sealed record DriftWindowTrace(double CenterMs, double PhaseMs, double DriftMs, bool Reanchored);

/// <param name="PhaseMs">The window's beat phase, unwrapped modulo half a beat: its slope over time refines the BPM.</param>
public sealed record SlopeWindowTrace(double CenterMs, double PhaseMs);

/// <summary>How one region was timed, filled in as it goes.</summary>
public sealed class RegionTrace
{
    public double StartMs { get; init; }
    public double EndMs { get; init; }

    /// <summary>The region's tempo as found (the windows' median, or the BPM given).</summary>
    public double EstimatedBpm { get; init; }

    /// <summary>The tempo its phase slope gives; null when not refined (a BPM given by hand, or too short).</summary>
    public double? RefinedBpm { get; set; }

    /// <summary>The phase slope (ms of phase per ms of time) the refinement came from.</summary>
    public double? Slope { get; set; }

    public List<SlopeWindowTrace> SlopeWindows { get; } = [];

    /// <summary>The tempo used.</summary>
    public double Bpm { get; set; }

    /// <summary>Where folding the whole region's flux into one beat put the beat, before the half-beat vote.</summary>
    public double FoldOffsetMs { get; set; }

    /// <summary>Bands 1–4's votes for the other half of the beat (positive) or this one (negative).</summary>
    public IReadOnlyList<double> BandVotes { get; set; } = [];

    /// <summary>The song's first strong onset's vote, weighted.</summary>
    public double FirstOnsetVote { get; set; }

    /// <summary>The biggest rises in loudness's vote.</summary>
    public double SectionStartVote { get; set; }

    /// <summary>All the votes: positive moved the beat by half a beat.</summary>
    public double Vote { get; set; }

    public bool HalfBeatShifted { get; set; }

    /// <summary>Where the region's first segment starts.</summary>
    public double OffsetMs { get; set; }

    /// <summary>The drift that re-anchors, with a BPM given by hand; null when the BPM was refined instead.</summary>
    public double? DriftToleranceMs { get; set; }

    public List<DriftWindowTrace> DriftWindows { get; } = [];
}
