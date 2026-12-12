namespace TaikoMapper.Remote;

/// <summary>
/// What the agent found in a song, for the analysis page to draw: the same timing, onset detection and grid snapping
/// generation starts from. The site only stores and serves it. Signals are sent as one byte per frame (base64), scaled
/// so 255 is a loud frame: a 5-minute song is about 1 MB.
/// </summary>
/// <param name="DurationMs">The decoded song's length.</param>
/// <param name="Strength">How sharply the sound rises at each moment (spectral flux): the onset detection function.</param>
/// <param name="Spectrum">How loud each frequency band is at each moment, from the lowest band up.</param>
/// <param name="Onsets">The peaks picked from <paramref name="Strength"/>, each snapped to the beat grid.</param>
/// <param name="Maps">The beatmaps sent with the song to compare with, in their order; null when none were.</param>
/// <param name="Peaks">How the onsets were picked from <paramref name="Strength"/> (older agents: null).</param>
/// <param name="Waveform">The song's waveform, as decoded on the PC (older agents: null).</param>
/// <param name="Internals">What timing detection weighed and decided (older agents: null).</param>
public sealed record AnalysisReport(
    double DurationMs,
    AnalysisTiming Timing,
    AnalysisSignal Strength,
    AnalysisSpectrum Spectrum,
    IReadOnlyList<AnalysisOnset> Onsets,
    IReadOnlyList<AnalysisMap>? Maps = null,
    AnalysisPeaks? Peaks = null,
    AnalysisWaveform? Waveform = null,
    AnalysisInternals? Internals = null);

/// <summary>
/// What timing detection weighed and decided (TimingAnalyzer's trace): the tempo it found window by window, the
/// regions that split the song into before and after merging those another explains, and how each region was timed.
/// </summary>
/// <param name="TempoWindows">8 s windows every 4 s; none with a BPM given by hand.</param>
/// <param name="RegionsFound">The regions before merging.</param>
public sealed record AnalysisInternals(
    IReadOnlyList<AnalysisTempoWindow> TempoWindows,
    IReadOnlyList<AnalysisRegion> RegionsFound,
    IReadOnlyList<AnalysisRegionTiming> Regions);

/// <param name="RawBpm">The window's own estimate.</param>
/// <param name="SmoothedBpm">After a median of three windows.</param>
/// <param name="SnappedBpm">After snapping a simple ratio of the song's tempo back to it: what splits regions.</param>
public sealed record AnalysisTempoWindow(double CenterMs, double RawBpm, double SmoothedBpm, double SnappedBpm);

public sealed record AnalysisRegion(double StartMs, double EndMs, double Bpm);

/// <summary>How one tempo region was timed.</summary>
/// <param name="EstimatedBpm">Its tempo as found (its windows' median, or the BPM given).</param>
/// <param name="RefinedBpm">From its phase slope; null when not refined.</param>
/// <param name="Bpm">The tempo used (the refined one taken as a whole number when within 0.3).</param>
/// <param name="FoldOffsetMs">Where folding the region into one beat put the beat, before the half-beat vote.</param>
/// <param name="BandVotes">Bands 1–4's votes for the other half of the beat (positive) or this one (negative).</param>
/// <param name="FirstOnsetVote">The first strong onset's vote, weighted.</param>
/// <param name="SectionStartVote">The biggest rises in loudness' vote.</param>
/// <param name="HalfBeatShifted">The votes came out positive: the beat was moved half a beat from the fold.</param>
/// <param name="OffsetMs">Where its first segment starts.</param>
/// <param name="Slope">The beat phase of each window refining the tempo: its slope is the correction.</param>
/// <param name="DriftToleranceMs">With a BPM given by hand: the drift that re-anchors; null otherwise.</param>
/// <param name="Drift">With a BPM given by hand: the phase tracked window by window, and where it re-anchored.</param>
public sealed record AnalysisRegionTiming(
    double StartMs,
    double EndMs,
    double EstimatedBpm,
    double? RefinedBpm,
    double Bpm,
    double FoldOffsetMs,
    IReadOnlyList<double> BandVotes,
    double FirstOnsetVote,
    double SectionStartVote,
    bool HalfBeatShifted,
    double OffsetMs,
    IReadOnlyList<AnalysisPhasePoint> Slope,
    double? DriftToleranceMs,
    IReadOnlyList<AnalysisDriftPoint> Drift);

public sealed record AnalysisPhasePoint(double TimeMs, double PhaseMs);

/// <param name="DriftMs">The tracked phase against the last anchor's.</param>
/// <param name="Reanchored">A new segment starts here.</param>
public sealed record AnalysisDriftPoint(double TimeMs, double DriftMs, bool Reanchored);

/// <summary>
/// The song's waveform, as the PC decoded it: the lowest and highest sample of each frame (frame i covers
/// i · 1000 / <paramref name="FrameRate"/> ms onwards, from the song's start).
/// </summary>
/// <param name="Values">Base64, two bytes a frame (its lowest, then its highest sample): 0–255 for −peak…+peak, 128 for
/// silence, the peak being the song's loudest sample.</param>
public sealed record AnalysisWaveform(double FrameRate, string Values);

/// <summary>
/// How the onsets were picked from the onset strength: a frame is an onset when it's a peak above the bar its
/// neighbourhood sets (its local mean times a factor), and no closer to the last one than a separation.
/// </summary>
/// <param name="Threshold">The bar at each frame of <see cref="AnalysisReport.Strength"/>, on its scale (base64).</param>
/// <param name="SeparationMs">The closest two onsets were kept (the stronger wins), at the song's main tempo.</param>
public sealed record AnalysisPeaks(string Threshold, double SeparationMs);

/// <summary>The song's timing.</summary>
/// <param name="Segments">One per tempo region, in order (osu!'s uninherited timing points).</param>
/// <param name="Confidence">How sure the tempo detection was, 0–1.</param>
/// <param name="Candidates">The tempos it weighed, best first.</param>
public sealed record AnalysisTiming(
    IReadOnlyList<AnalysisSegment> Segments,
    double Confidence,
    bool BpmOverridden,
    bool OffsetOverridden,
    IReadOnlyList<AnalysisTempo> Candidates);

/// <param name="StartMs">Where the segment's first beat (and bar) is.</param>
public sealed record AnalysisSegment(double StartMs, double Bpm, int BeatsPerMeasure);

/// <param name="Strength">How strongly the song repeats at this tempo, relative to the best candidate.</param>
public sealed record AnalysisTempo(double Bpm, double Strength);

/// <summary>A signal sampled at <paramref name="FrameRate"/>: frame i is at <paramref name="FirstMs"/> + i · 1000 / FrameRate.</summary>
/// <param name="Values">Base64, one byte per frame: 0–255 for 0 to the song's loud frames (its 99.5th percentile).</param>
public sealed record AnalysisSignal(double FrameRate, double FirstMs, string Values);

/// <summary>A spectrogram: <paramref name="Bands"/> log-spaced frequency bands per frame, from the lowest up.</summary>
/// <param name="Values">Base64, one byte per band per frame (frame-major): each band's loudness on a log scale, from
/// its own quiet (5th percentile) to its own loud (99.5th).</param>
public sealed record AnalysisSpectrum(double FrameRate, double FirstMs, int Bands, double MinHz, double MaxHz, string Values);

/// <summary>A detected onset and where it snapped.</summary>
/// <param name="TimeMs">Where it was detected.</param>
/// <param name="Strength">Its peak, on <see cref="AnalysisReport.Strength"/>'s scale (0–1, can exceed 1).</param>
/// <param name="SnappedMs">The grid tick it snapped to.</param>
/// <param name="Divisor">That tick's beat divisor, the coarsest grid it is on: 1 (on the beat), 2 (1/2), 3 (1/3), 4, 6, 8, 12 or 16.</param>
/// <param name="ResidualMs">How far the onset was from the tick (onset − tick: positive is late).</param>
/// <param name="OnTick">Close enough to the tick to count as on the grid.</param>
public sealed record AnalysisOnset(double TimeMs, double Strength, double SnappedMs, int Divisor, double ResidualMs, bool OnTick);

/// <summary>
/// An osu!taiko beatmap sent with the song, read by osu!'s own code on the PC: its timing and what it plays, to compare
/// the analysis with.
/// </summary>
/// <param name="Index">Which of the maps sent it is, from 0.</param>
/// <param name="Problem">Why it couldn't be read, or null; when set, the other fields are empty.</param>
/// <param name="Version">The difficulty's name.</param>
/// <param name="AudioFile">The song file it plays, as the map names it.</param>
/// <param name="StarRating">Its osu!taiko star rating, without mods.</param>
/// <param name="Timing">Its uninherited timing points, in order.</param>
/// <param name="Notes">Its hits, in order.</param>
/// <param name="Rolls">Its drum rolls and swells, in order.</param>
/// <param name="Model">What the PC's model thinks of its notes (older agents, or one that couldn't read it: null).</param>
public sealed record AnalysisMap(
    int Index,
    string? Problem,
    string Version,
    string Creator,
    string Artist,
    string Title,
    string AudioFile,
    double StarRating,
    IReadOnlyList<AnalysisSegment> Timing,
    IReadOnlyList<AnalysisNote> Notes,
    IReadOnlyList<AnalysisRoll> Rolls,
    AnalysisModelView? Model = null);

/// <summary>A hit of a beatmap: a don, or a kat; big ones are hit with both hands.</summary>
public sealed record AnalysisNote(double TimeMs, bool Kat, bool Big);

/// <summary>A drum roll (big or not) or a swell of a beatmap.</summary>
public sealed record AnalysisRoll(double StartMs, double EndMs, bool Swell, bool Big);

/// <summary>
/// What the PC's model thinks of a map, note by note: it reads the map tick by tick on the map's own timing, as it read
/// the maps it learned from, and says how likely each note was there given the song and the map up to it (training's
/// class weights divided out). A likely note is one the model would have placed; an unlikely one, something it doesn't
/// hear or doesn't expect.
/// </summary>
/// <param name="Model">The model, as the agent names it.</param>
/// <param name="Style">The mapper whose learned style read the map (its creator), or null for the generic style.</param>
/// <param name="Hit">
/// Per note, in the order of <see cref="AnalysisMap.Notes"/>: how likely a note (a don or a kat, small or big) was on its
/// tick; null for a note off the map's grid.
/// </param>
/// <param name="Colour">Per note: given a note there, how likely its colour.</param>
/// <param name="Size">Per note: given a note of its colour there, how likely its size (small, or big).</param>
/// <param name="Rolls">
/// Per roll, in the order of <see cref="AnalysisMap.Rolls"/>: how likely a roll of its kind (a drum roll, or a swell)
/// was to start there; null for one too short to play, or a model without rolls.
/// </param>
/// <param name="ExpectedTimes">
/// The ticks where the model put at least <see cref="ExpectedFloor"/> on a note, the map's or not: their times in ms,
/// float32 little-endian, base64.
/// </param>
/// <param name="ExpectedLevels">How likely a note was on each of those ticks, one byte each (255 = certain), base64.</param>
public sealed record AnalysisModelView(
    string Model,
    string? Style,
    IReadOnlyList<double?> Hit,
    IReadOnlyList<double?> Colour,
    IReadOnlyList<double?> Size,
    IReadOnlyList<double?> Rolls,
    string ExpectedTimes,
    string ExpectedLevels)
{
    /// <summary>The least likelihood of a note at which a tick is in <see cref="ExpectedTimes"/>.</summary>
    public const double ExpectedFloor = 0.02;
}
