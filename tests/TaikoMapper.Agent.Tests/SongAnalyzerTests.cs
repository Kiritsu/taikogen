using System.Text.Json;
using NUnit.Framework;
using TaikoMapper.Agent;
using TaikoMapper.Audio.Decoding;
using TaikoMapper.Remote;

namespace TaikoMapper.Agent.Tests;

public class SongAnalyzerTests
{
    private const int Rate = 44100;

    /// <summary>A kick (a falling low tone) on every beat at <paramref name="bpm"/>, from <paramref name="firstBeatMs"/>.</summary>
    private static MonoAudio Kicks(double bpm, double firstBeatMs, double seconds)
    {
        var samples = new float[(int)(seconds * Rate)];
        var random = new Random(1);
        for (var beat = firstBeatMs / 1000.0; beat < seconds; beat += 60.0 / bpm)
        {
            var start = (int)(beat * Rate);
            for (var i = 0; i < Rate / 8 && start + i < samples.Length; i++)
            {
                var t = (double)i / Rate;
                var envelope = Math.Exp(-t * 30);
                samples[start + i] += (float)(envelope * (0.8 * Math.Sin(2 * Math.PI * (55 + 90 * Math.Exp(-t * 40)) * t) + 0.2 * (random.NextDouble() * 2 - 1)));
            }
        }
        return new MonoAudio(samples, Rate);
    }

    [Test]
    public void The_report_has_the_songs_timing_onsets_and_signals()
    {
        var report = SongAnalyzer.Analyze(Kicks(120, 250, 16), new AnalysisRequest());

        var strength = Convert.FromBase64String(report.Strength.Values);
        var spectrum = Convert.FromBase64String(report.Spectrum.Values);
        var kicks = Enumerable.Range(0, 32).Select(i => 250 + i * 500.0).ToList();
        var found = kicks.Count(k => report.Onsets.Any(o => Math.Abs(o.TimeMs - k) < 25));
        Assert.Multiple(() =>
        {
            Assert.That(report.DurationMs, Is.EqualTo(16000).Within(1));
            Assert.That(report.Timing.Segments, Has.Count.GreaterThanOrEqualTo(1));
            Assert.That(report.Timing.Segments[0].Bpm % 120, Is.EqualTo(0).Within(0.5).Or.EqualTo(120).Within(0.5), "120 BPM or a multiple");
            Assert.That(found, Is.GreaterThanOrEqualTo(30), "an onset at (nearly) every kick");
            Assert.That(report.Onsets.Max(o => o.Strength), Is.GreaterThan(0.5), "kicks are the loud frames");
            Assert.That(strength.Length, Is.EqualTo(16.0 * report.Strength.FrameRate).Within(10), "one byte a frame");
            Assert.That(report.Spectrum.Bands, Is.EqualTo(16));
            Assert.That(spectrum.Length % report.Spectrum.Bands, Is.Zero);
            Assert.That(spectrum.Length / report.Spectrum.Bands, Is.EqualTo(16.0 * report.Spectrum.FrameRate).Within(5));
            Assert.That(report.Onsets.Select(o => o.TimeMs), Is.Ordered);
        });
    }

    [Test]
    public void The_report_says_how_the_onsets_were_picked()
    {
        var report = SongAnalyzer.Analyze(Kicks(120, 250, 16), new AnalysisRequest());

        var strength = Convert.FromBase64String(report.Strength.Values);
        var threshold = Convert.FromBase64String(report.Peaks!.Threshold);
        var frameMs = 1000.0 / report.Strength.FrameRate;
        int Frame(double ms) => (int)Math.Round((ms - report.Strength.FirstMs) / frameMs);
        Assert.Multiple(() =>
        {
            Assert.That(threshold, Has.Length.EqualTo(strength.Length), "a bar for each frame of the strength");
            Assert.That(report.Peaks.SeparationMs, Is.InRange(7.0, 30.0));
            Assert.That(report.Onsets.Count(o => strength[Frame(o.TimeMs)] + 1 >= threshold[Frame(o.TimeMs)]),
                Is.EqualTo(report.Onsets.Count), "every onset is a peak over its bar (to a byte's rounding)");
            Assert.That(report.Onsets.All(o => threshold[Frame(o.TimeMs)] > 0), Is.True, "a bar wherever there's an onset");
        });
    }

    [Test]
    public void The_waveform_shows_each_kick_against_silence()
    {
        var report = SongAnalyzer.Analyze(Kicks(120, 250, 4), new AnalysisRequest());

        var values = Convert.FromBase64String(report.Waveform!.Values);
        var rate = report.Waveform.FrameRate;
        (byte Low, byte High) At(double ms) => (values[2 * (int)(ms * rate / 1000)], values[2 * (int)(ms * rate / 1000) + 1]);
        Assert.Multiple(() =>
        {
            Assert.That(values.Length, Is.EqualTo(2 * 4 * rate).Within(2), "two bytes a frame");
            Assert.That(At(100), Is.EqualTo(((byte)128, (byte)128)), "silence before the first kick");
            var kick = At(260);
            Assert.That(kick.High, Is.GreaterThan(200), "a kick reaches near the peak");
            Assert.That(kick.Low, Is.LessThan(100), "and swings below silence");
            Assert.That(values.Max(), Is.LessThanOrEqualTo(255));
            Assert.That(Enumerable.Range(0, values.Length / 2).All(f => values[2 * f] <= values[2 * f + 1]), Is.True, "lowest under highest");
        });
    }

    [Test]
    public void The_report_says_how_the_timing_was_found()
    {
        var detected = SongAnalyzer.Analyze(Kicks(120, 250, 24), new AnalysisRequest());
        var byHand = SongAnalyzer.Analyze(Kicks(120, 250, 24), new AnalysisRequest(Bpm: 120));
        var pinned = SongAnalyzer.Analyze(Kicks(120, 250, 8), new AnalysisRequest(Bpm: 120, OffsetMs: 250));

        Assert.Multiple(() =>
        {
            Assert.That(detected.Internals!.TempoWindows, Is.Not.Empty);
            Assert.That(detected.Internals.Regions.Select(r => r.Bpm), Is.EqualTo(detected.Timing.Segments.Select(s => s.Bpm)));
            Assert.That(detected.Internals.Regions[0].OffsetMs, Is.EqualTo(detected.Timing.Segments[0].StartMs).Within(0.01));
            Assert.That(byHand.Internals!.TempoWindows, Is.Empty, "no tempo detection with a BPM given");
            Assert.That(byHand.Internals.Regions.Single().DriftToleranceMs, Is.Not.Null);
            Assert.That(pinned.Internals!.Regions, Is.Empty, "nothing detected with both given");
        });
    }

    [Test]
    public void Timing_set_by_hand_is_used()
    {
        var report = SongAnalyzer.Analyze(Kicks(120, 250, 8), new AnalysisRequest(Bpm: 100, OffsetMs: 40));

        Assert.Multiple(() =>
        {
            Assert.That(report.Timing.BpmOverridden, Is.True);
            Assert.That(report.Timing.OffsetOverridden, Is.True);
            Assert.That(report.Timing.Segments.Single().Bpm, Is.EqualTo(100));
            Assert.That(report.Timing.Segments.Single().StartMs, Is.EqualTo(40));
        });
    }

    /// <summary>The names js/analyze.js reads (the agent writes the report with JsonSerializerDefaults.Web).</summary>
    [Test]
    public void The_report_has_the_names_the_page_reads()
    {
        var report = SongAnalyzer.Analyze(Kicks(120, 250, 4), new AnalysisRequest());
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(report, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var root = json.RootElement;

        string[] Names(JsonElement element) => [.. element.EnumerateObject().Select(p => p.Name)];
        Assert.Multiple(() =>
        {
            Assert.That(Names(root), Is.SupersetOf(new[] { "durationMs", "timing", "strength", "spectrum", "onsets" }));
            Assert.That(Names(root.GetProperty("timing")), Is.SupersetOf(new[] { "segments", "confidence", "bpmOverridden", "offsetOverridden", "candidates" }));
            Assert.That(Names(root.GetProperty("timing").GetProperty("segments")[0]), Is.SupersetOf(new[] { "startMs", "bpm", "beatsPerMeasure" }));
            Assert.That(Names(root.GetProperty("strength")), Is.SupersetOf(new[] { "frameRate", "firstMs", "values" }));
            Assert.That(Names(root.GetProperty("spectrum")), Is.SupersetOf(new[] { "frameRate", "firstMs", "bands", "values" }));
            Assert.That(Names(root.GetProperty("onsets")[0]), Is.SupersetOf(new[] { "timeMs", "strength", "snappedMs", "divisor", "residualMs", "onTick" }));
            Assert.That(Names(root.GetProperty("peaks")), Is.SupersetOf(new[] { "threshold", "separationMs" }));
            Assert.That(Names(root.GetProperty("waveform")), Is.SupersetOf(new[] { "frameRate", "values" }));
            Assert.That(Names(root.GetProperty("internals")), Is.SupersetOf(new[] { "tempoWindows", "regionsFound", "regions" }));
            Assert.That(Names(root.GetProperty("internals").GetProperty("regions")[0]), Is.SupersetOf(new[]
            {
                "startMs", "endMs", "estimatedBpm", "refinedBpm", "bpm", "foldOffsetMs", "bandVotes", "firstOnsetVote",
                "sectionStartVote", "halfBeatShifted", "offsetMs", "slope", "driftToleranceMs", "drift",
            }));
        });
    }
}
