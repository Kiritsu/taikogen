using TaikoMapper.Audio.Decoding;
using TaikoMapper.Audio.Grid;
using TaikoMapper.Audio.Onsets;
using TaikoMapper.Audio.Timing;
using TaikoMapper.Domain.Rhythm;
using TaikoMapper.Remote;

namespace TaikoMapper.Agent;

/// <summary>
/// Analyses a song for the analysis page: the timing, onset detection and grid snapping generation starts from, plus a
/// spectrogram to see them against, packed into an <see cref="AnalysisReport"/>.
/// </summary>
public static class SongAnalyzer
{
    /// <summary>The spectrogram's analysis: 46 ms windows, 100 frames a second, 16 bands (each about 0.6 octave).</summary>
    private const int SpectrumFrameSize = 2048;
    private const int SpectrumHopSize = 441;
    private const int SpectrumBands = 16;

    /// <summary>The waveform's frames: 5 ms, fine enough to see a hit's attack against the beat.</summary>
    private const int WaveformFrameRate = 200;

    private const double LoudPercentile = 0.995;
    private const double QuietPercentile = 0.05;

    /// <param name="maps">Beatmaps (.osu) to compare with, reported in <see cref="AnalysisReport.Maps"/>.</param>
    /// <param name="model">The PC's model, to say what it thinks of each map's notes; null says nothing.</param>
    public static AnalysisReport Analyze(string audioPath, AnalysisRequest request, IReadOnlyList<string>? maps = null, LoadedModel? model = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var audio = AudioDecoder.Decode(audioPath);
        var report = Analyze(audio, request);
        return maps is { Count: > 0 }
            ? report with { Maps = ReferenceMaps.Read(maps, model is null ? null : ModelViews.For(audio, model)) }
            : report;
    }

    public static AnalysisReport Analyze(MonoAudio audio, AnalysisRequest request)
    {
        ArgumentNullException.ThrowIfNull(audio);
        ArgumentNullException.ThrowIfNull(request);
        // As generation does (StyleGenerator): the same analysers, so the page shows what the model is given.
        // The trace only records what timing detection weighed: the timing is the same as without it.
        var trace = new TimingTrace();
        var analysis = new RhythmAnalyzer().Analyze(audio, request.Bpm, request.OffsetMs, trace);
        var picker = new OnsetPeakPicker();
        var grid = new GridAnalyzer(picker: picker).Build(analysis);
        var spectrum = new SpectralFluxAnalyzer(SpectrumFrameSize, SpectrumHopSize, SpectrumBands).Analyze(audio);
        return Report(audio, analysis, grid, spectrum, picker) with { Internals = Internals(trace) };
    }

    private static AnalysisInternals Internals(TimingTrace trace) => new(
        [.. trace.TempoWindows.Select(w => new AnalysisTempoWindow(Round(w.CenterMs, 1), Round(w.RawBpm, 2), Round(w.SmoothedBpm, 2), Round(w.SnappedBpm, 2)))],
        [.. trace.RegionsFound.Select(r => new AnalysisRegion(Round(r.StartMs, 1), Round(r.EndMs, 1), Round(r.Bpm, 3)))],
        [.. trace.Regions.Select(r => new AnalysisRegionTiming(
            Round(r.StartMs, 1),
            Round(r.EndMs, 1),
            Round(r.EstimatedBpm, 3),
            r.RefinedBpm is { } refined ? Round(refined, 3) : null,
            Round(r.Bpm, 3),
            Round(r.FoldOffsetMs, 2),
            [.. r.BandVotes.Select(v => Round(v, 3))],
            Round(r.FirstOnsetVote, 3),
            Round(r.SectionStartVote, 3),
            r.HalfBeatShifted,
            Round(r.OffsetMs, 2),
            [.. r.SlopeWindows.Select(w => new AnalysisPhasePoint(Round(w.CenterMs, 1), Round(w.PhaseMs, 2)))],
            r.DriftToleranceMs is { } tolerance ? Round(tolerance, 1) : null,
            [.. r.DriftWindows.Select(w => new AnalysisDriftPoint(Round(w.CenterMs, 1), Round(w.DriftMs, 2), w.Reanchored))]))]);

    private static AnalysisReport Report(MonoAudio audio, RhythmAnalysis analysis, RhythmGrid grid, OnsetEnvelope spectrum, OnsetPeakPicker picker)
    {
        var envelope = analysis.Onsets;
        var loud = Math.Max(Percentile(envelope.Flux, LoudPercentile), 1e-9);

        var best = analysis.Candidates.Count > 0 ? Math.Max(analysis.Candidates.Max(c => c.Strength), 1e-9) : 1.0;
        var timing = new AnalysisTiming(
            [.. analysis.Segments.Select(s => new AnalysisSegment(Round(s.StartMs, 2), Round(s.Bpm, 3), s.BeatsPerMeasure))],
            Round(analysis.Confidence, 3),
            analysis.BpmOverridden,
            analysis.OffsetOverridden,
            [.. analysis.Candidates.Take(8).Select(c => new AnalysisTempo(Round(c.Bpm, 2), Round(c.Strength / best, 3)))]);

        var strength = new AnalysisSignal(
            Round(envelope.FrameRate, 4),
            Round(envelope.FrameToMs(0), 3),
            Convert.ToBase64String(Scale(envelope.Flux, 0.0, loud)));

        var onsets = grid.Onsets
            .OrderBy(o => o.Onset.TimeMs)
            .Select(o => new AnalysisOnset(
                Round(o.Onset.TimeMs, 1),
                Round(PeakNear(envelope, o.Onset.TimeMs) / loud, 3),
                Round(o.SnappedMs, 1),
                (int)o.Divisor,
                Round(o.ResidualMs, 1),
                o.OnTick))
            .ToList();

        // GridAnalyzer picks at the main tempo, against these bars.
        var peaks = new AnalysisPeaks(
            Convert.ToBase64String(Scale(picker.Thresholds(envelope), 0.0, loud)),
            Round(picker.MinSeparationMs(analysis.PrimarySegment.Bpm), 2));

        return new AnalysisReport(Round(audio.DurationSeconds * 1000.0, 1), timing, strength, Spectrum(spectrum), onsets, Peaks: peaks, Waveform: Waveform(audio));
    }

    /// <summary>Each band on a log scale, from its own quiet (5th percentile) to its own loud (99.5th), one byte a value.</summary>
    private static AnalysisSpectrum Spectrum(OnsetEnvelope spectrum)
    {
        var bands = spectrum.BandCount;
        var frames = bands == 0 ? 0 : spectrum.Bands.Length / bands;
        var values = new byte[frames * bands];
        var column = new double[frames];
        for (var b = 0; b < bands; b++)
        {
            for (var f = 0; f < frames; f++)
                column[f] = Math.Log(1.0 + spectrum.Bands[f * bands + b]);
            var scaled = Scale(column, Percentile(column, QuietPercentile), Percentile(column, LoudPercentile));
            for (var f = 0; f < frames; f++)
                values[f * bands + b] = scaled[f];
        }

        // The bands split the FFT's bins 1…N/2 on a log scale (SpectralFluxAnalyzer): from one bin's width to Nyquist.
        var binHz = (double)spectrum.SampleRate / spectrum.FrameSize;
        return new AnalysisSpectrum(
            Round(spectrum.FrameRate, 4),
            Round(spectrum.FrameToMs(0), 3),
            bands,
            Round(binHz, 2),
            spectrum.SampleRate / 2.0,
            Convert.ToBase64String(values));
    }

    /// <summary>
    /// Each frame's lowest and highest sample, against the song's peak: its 99.99th percentile, so a few overs (a decoded
    /// MP3 goes past 1 between samples) don't shrink the rest.
    /// </summary>
    private static AnalysisWaveform Waveform(MonoAudio audio)
    {
        var samples = audio.AsSpan();
        var peak = PeakLevel(samples);
        var frames = (int)Math.Ceiling((double)samples.Length * WaveformFrameRate / audio.SampleRate);
        var values = new byte[frames * 2];
        static byte Level(float v, float peak) => (byte)Math.Round(Math.Clamp(v / peak, -1f, 1f) * 127f + 128f);
        for (var f = 0; f < frames; f++)
        {
            var from = (int)((long)f * audio.SampleRate / WaveformFrameRate);
            var to = Math.Min(samples.Length, (int)((long)(f + 1) * audio.SampleRate / WaveformFrameRate));
            var low = 0f;
            var high = 0f;
            for (var i = from; i < to; i++)
            {
                low = Math.Min(low, samples[i]);
                high = Math.Max(high, samples[i]);
            }
            values[2 * f] = Level(low, peak);
            values[2 * f + 1] = Level(high, peak);
        }
        return new AnalysisWaveform(WaveformFrameRate, Convert.ToBase64String(values));
    }

    /// <summary>The 99.99th percentile of the samples' size, from a histogram (sorting millions of samples is slow).</summary>
    private static float PeakLevel(ReadOnlySpan<float> samples)
    {
        var loudest = 0f;
        foreach (var sample in samples)
            loudest = Math.Max(loudest, Math.Abs(sample));
        if (loudest <= 0f)
            return 1e-9f;
        const int bins = 4096;
        var counts = new int[bins];
        foreach (var sample in samples)
            counts[Math.Min(bins - 1, (int)(Math.Abs(sample) / loudest * bins))]++;
        var above = (long)(samples.Length * 0.0001);
        for (var bin = bins - 1; bin > 0; bin--)
        {
            above -= counts[bin];
            if (above < 0)
                return Math.Max(1e-9f, (bin + 1f) / bins * loudest);
        }
        return loudest;
    }

    /// <summary>The envelope's highest frame within one frame of <paramref name="timeMs"/>: the onset's peak.</summary>
    private static double PeakNear(OnsetEnvelope envelope, double timeMs)
    {
        if (envelope.Count == 0)
            return 0.0;
        var frame = (int)Math.Round((timeMs / 1000.0 * envelope.SampleRate - envelope.FrameSize / 2.0) / envelope.HopSize);
        var peak = 0.0;
        for (var f = Math.Max(0, frame - 1); f <= Math.Min(envelope.Count - 1, frame + 1); f++)
            peak = Math.Max(peak, envelope.Flux[f]);
        return peak;
    }

    /// <summary>Maps <paramref name="low"/>…<paramref name="high"/> to 0…255, clipping outside it.</summary>
    private static byte[] Scale(double[] values, double low, double high)
    {
        var range = Math.Max(high - low, 1e-9);
        var bytes = new byte[values.Length];
        for (var i = 0; i < values.Length; i++)
            bytes[i] = (byte)Math.Round(Math.Clamp((values[i] - low) / range, 0.0, 1.0) * 255.0);
        return bytes;
    }

    private static double Percentile(double[] values, double p)
    {
        if (values.Length == 0)
            return 0.0;
        var sorted = (double[])values.Clone();
        Array.Sort(sorted);
        return sorted[Math.Min(sorted.Length - 1, (int)(p * sorted.Length))];
    }

    private static double Round(double value, int digits) => Math.Round(value, digits);
}
