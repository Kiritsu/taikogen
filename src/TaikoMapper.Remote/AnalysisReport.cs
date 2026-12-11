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
public sealed record AnalysisReport(
    double DurationMs,
    AnalysisTiming Timing,
    AnalysisSignal Strength,
    AnalysisSpectrum Spectrum,
    IReadOnlyList<AnalysisOnset> Onsets,
    IReadOnlyList<AnalysisMap>? Maps = null,
    AnalysisPeaks? Peaks = null,
    AnalysisWaveform? Waveform = null);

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
    IReadOnlyList<AnalysisRoll> Rolls);

/// <summary>A hit of a beatmap: a don, or a kat; big ones are hit with both hands.</summary>
public sealed record AnalysisNote(double TimeMs, bool Kat, bool Big);

/// <summary>A drum roll (big or not) or a swell of a beatmap.</summary>
public sealed record AnalysisRoll(double StartMs, double EndMs, bool Swell, bool Big);
