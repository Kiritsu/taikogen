using System.Collections.Concurrent;
using TaikoMapper.Audio.Decoding;
using TaikoMapper.Audio.Onsets;
using TaikoMapper.Audio.Timing;
using TaikoMapper.Beatmap.IO;
using TaikoMapper.Domain.Timing;

namespace TaikoMapper.Ml.Evaluation;

/// <summary>How the detected timing compares to a map's human (ground-truth) timing points.</summary>
/// <param name="OffsetPhaseErrorMs">|<paramref name="SignedOffsetErrorMs"/>|.</param>
/// <param name="SignedOffsetErrorMs">Detected minus human offset, wrapped to ±½ beat: positive = our grid is late.</param>
/// <param name="AudioFormat">The song's file extension (".mp3", ".ogg"…), since decoders differ in their start delay.</param>
/// <param name="AutoBpm">The first segment's BPM from the fully automatic path generation uses (detected, refined, tempo changes found).</param>
/// <param name="AutoSegments">How many timing points that automatic path made.</param>
/// <param name="AutoOffsetErrorMs">Its first segment's offset error against the map's beat (wrapped, absolute); NaN unless its BPM matches the map's or half of it.</param>
/// <param name="AutoBeatAgreement">Share of the map's beats, over the whole song, within 20 ms of that automatic grid (at the matching octave).</param>
public sealed record TimingEvalResult(
    string Id,
    double HumanBpm,
    double DetectedBpm,
    double OffsetPhaseErrorMs,
    int HumanTimingPoints,
    int DetectedSegments,
    double SignedOffsetErrorMs = 0,
    string AudioFormat = "",
    double AutoBpm = 0,
    int AutoSegments = 0,
    double AutoOffsetErrorMs = double.NaN,
    double AutoBeatAgreement = 0);

/// <summary>
/// Scores <see cref="TimingAnalyzer"/> against a folder of taiko maps whose human timing points are
/// the ground truth: per map it reports the offset-phase error, the auto-detected BPM vs the map's
/// BPM, and the detected-vs-human timing-point counts. Runs in parallel and caches the per-song
/// onset envelope (the expensive part), like the corpus builder.
/// </summary>
/// <remarks>
/// The folder may hold extracted beatmap sets and <c>.osz</c> archives, read in place (<see cref="BeatmapFolder"/>).
/// </remarks>
public sealed class TimingEvaluator
{
    private sealed record Job(string Source, string AudioPath, string Id, double Bpm, double OffsetMs, (double Time, double BeatLength)[] Points);

    private const double AgreementToleranceMs = 20.0;

    /// <param name="sample">Evaluate only this many sets, spread evenly over the folder (same ones every run), for quick comparisons.</param>
    public IReadOnlyList<TimingEvalResult> Evaluate(string folder, Action<string>? log = null, int? maxParallelism = null, int? sample = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        var sets = BeatmapFolder.FindSets(folder);
        if (sample is > 0 && sample.Value < sets.Count)
            sets = [.. Enumerable.Range(0, sample.Value).Select(k => sets[(int)((long)k * sets.Count / sample.Value)])];

        // One beatmap set per worker: its song is analysed once for all its maps, then dropped, so memory and
        // temporary disk stay small however many sets the folder holds.
        var results = new ConcurrentBag<TimingEvalResult>();
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = maxParallelism is > 0 ? maxParallelism.Value : Environment.ProcessorCount,
        };

        Parallel.ForEach(sets, options, set =>
        {
            try
            {
                BeatmapFolder.ReadSet(set, song => EvaluateSong(song, results, log));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                log?.Invoke($"skip {Path.GetFileName(set)}: {ex.GetType().Name}");
            }
        });

        return results.OrderBy(r => r.Id, StringComparer.Ordinal).ToList();
    }

    private static void EvaluateSong(SongMaps song, ConcurrentBag<TimingEvalResult> results, Action<string>? log)
    {
        var jobs = new List<Job>();
        foreach (var map in song.Maps)
        {
            var timingPoints = map.Beatmap.ControlPointInfo.TimingPoints;
            if (timingPoints.Count == 0 || timingPoints[0].BeatLength <= 0)
                continue;
            if (timingPoints.Any(p => p.BeatLength <= 0))
                continue;
            jobs.Add(new Job(map.Source, map.AudioPath,
                $"{map.Beatmap.Metadata.Author.Username}/{map.Beatmap.BeatmapInfo.DifficultyName}",
                60_000.0 / timingPoints[0].BeatLength, timingPoints[0].Time, [.. timingPoints.Select(p => (p.Time, p.BeatLength))]));
        }
        if (jobs.Count == 0)
            return;

        OnsetEnvelope envelope;
        try
        {
            // Coarse window (1024/256) for tempo + offset — the same analysis generation uses for timing.
            envelope = new SpectralFluxAnalyzer(1024, 256).Analyze(AudioDecoder.Decode(song.AudioPath));
        }
        catch (Exception ex)
        {
            log?.Invoke($"skip {Path.GetFileName(jobs[0].Source)}: {ex.GetType().Name}");
            return;
        }

        var detectedBpm = new TempoEstimator().Estimate(envelope).Bpm;
        // The fully automatic path, as generation runs it (RhythmAnalyzer without overrides): one per song.
        var auto = new TimingAnalyzer().AnalyzeMultiTempo(envelope, detectedBpm);
        foreach (var job in jobs)
        {
            try
            {
                var segments = new TimingAnalyzer().Analyze(envelope, job.Bpm);
                var beatMs = 60_000.0 / job.Bpm;
                var signedError = WrapHalf(segments[0].StartMs - job.OffsetMs, beatMs);
                var phaseError = Math.Abs(signedError);
                var format = Path.GetExtension(job.AudioPath).ToLowerInvariant();
                var autoBpm = auto[0].Bpm;
                var autoOffsetError = Math.Abs(autoBpm - job.Bpm) <= 2 || Math.Abs(autoBpm - job.Bpm / 2) <= 2
                    ? Math.Abs(WrapHalf(auto[0].StartMs - job.OffsetMs, beatMs))
                    : double.NaN;

                var agreement = BeatAgreement(job.Points, auto, envelope.FrameToMs(envelope.Count - 1));

                results.Add(new TimingEvalResult(job.Id, job.Bpm, detectedBpm, phaseError, job.Points.Length, segments.Count, signedError, format,
                    autoBpm, auto.Count, autoOffsetError, agreement));
                log?.Invoke($"{job.Id}: offsetErr {phaseError,4:F0}ms  bpm {detectedBpm:F1}/{job.Bpm:F1}  segs {segments.Count}/{job.Points.Length}  signed {signedError:+0;-0;0}ms {format}  auto {autoBpm:F2}bpm/{auto.Count}segs {agreement:P0} beats");
            }
            catch (Exception ex)
            {
                log?.Invoke($"skip {Path.GetFileName(job.Source)}: {ex.GetType().Name}");
            }
        }
    }

    /// <summary>
    /// Share of the map's beats, from its first timing point to the song's end, within <see cref="AgreementToleranceMs"/>
    /// of the automatic grid: its beats when its BPM is the map's or double, its half-beats when half; a beat under a
    /// segment at any other tempo counts as a miss.
    /// </summary>
    private static double BeatAgreement((double Time, double BeatLength)[] points, IReadOnlyList<TimingSegment> auto, double endMs)
    {
        int total = 0, close = 0;
        for (var p = 0; p < points.Length; p++)
        {
            var (start, beatLength) = points[p];
            var stop = p + 1 < points.Length ? points[p + 1].Time : endMs;
            for (var t = start; t < stop - 1; t += beatLength)
            {
                total++;
                var segment = auto[0];
                foreach (var candidate in auto)
                    if (candidate.StartMs <= t + 1)
                        segment = candidate;

                var autoBeat = 60_000.0 / segment.Bpm;
                var ratio = beatLength / autoBeat; // our BPM over the map's
                double step;
                if (Math.Abs(ratio - 1) < 0.03 || Math.Abs(ratio - 2) < 0.06)
                    step = autoBeat;
                else if (Math.Abs(ratio - 0.5) < 0.015)
                    step = autoBeat / 2;
                else
                    continue;
                if (Math.Abs(WrapHalf(t - segment.StartMs, step)) <= AgreementToleranceMs)
                    close++;
            }
        }
        return total == 0 ? 0 : (double)close / total;
    }

    private static double WrapHalf(double x, double m)
    {
        var r = ((x % m) + m) % m;
        return r > m / 2.0 ? r - m : r;
    }
}
