using NUnit.Framework;
using TaikoMapper.Audio.Onsets;
using TaikoMapper.Ml.Inference;

namespace TaikoMapper.Ml.Tests.Inference;

public class SectionLoudnessTests
{
    private const int SampleRate = 44100;
    private const int HopSize = 128;
    private const int FrameSize = 512;
    private const int Bands = 6;

    /// <summary>An envelope whose band energies are <paramref name="quiet"/> before <paramref name="switchMs"/> and <paramref name="loud"/> after.</summary>
    private static OnsetEnvelope Envelope(double seconds, double switchMs, double quiet, double loud)
    {
        var frames = (int)(seconds * SampleRate / HopSize);
        var energy = new double[frames * Bands];
        for (var f = 0; f < frames; f++)
        {
            var ms = (f * HopSize + FrameSize / 2.0) / SampleRate * 1000.0;
            for (var b = 0; b < Bands; b++)
                energy[f * Bands + b] = ms < switchMs ? quiet : loud;
        }
        return new OnsetEnvelope(new double[frames], SampleRate, HopSize, FrameSize, energy, Bands);
    }

    [Test]
    public void Quiet_sections_score_below_zero_and_loud_ones_above()
    {
        var envelope = Envelope(seconds: 60, switchMs: 30_000, quiet: 1.0, loud: 3.0);
        double[] ticks = [5_000, 15_000, 45_000, 55_000];

        var score = StyleGenerator.SectionLoudness(envelope, ticks);

        Assert.Multiple(() =>
        {
            Assert.That(score[0], Is.EqualTo(-1.0).Within(1e-3), "two equal halves: the quiet half is one deviation below");
            Assert.That(score[1], Is.EqualTo(-1.0).Within(1e-3));
            Assert.That(score[2], Is.EqualTo(1.0).Within(1e-3));
            Assert.That(score[3], Is.EqualTo(1.0).Within(1e-3));
        });
    }

    [Test]
    public void A_lone_outburst_is_clipped_at_two_deviations()
    {
        var envelope = Envelope(seconds: 60, switchMs: 60_000, quiet: 1.0, loud: 1.0);
        var frames = envelope.Count;
        var loudFrom = (int)(50_000 / 1000.0 * SampleRate / HopSize);
        for (var f = loudFrom; f < frames; f++)
            for (var b = 0; b < Bands; b++)
                envelope.Bands[f * Bands + b] = 100.0;
        var ticks = Enumerable.Range(0, 60).Select(s => s * 1000.0 + 500).ToArray();

        var score = StyleGenerator.SectionLoudness(envelope, ticks);

        Assert.Multiple(() =>
        {
            Assert.That(score.Max(), Is.EqualTo(2.0f), "the outburst is capped");
            Assert.That(score.Min(), Is.GreaterThanOrEqualTo(-2.0f));
        });
    }

    [Test]
    public void A_song_at_one_level_scores_zero_everywhere()
    {
        var envelope = Envelope(seconds: 20, switchMs: 0, quiet: 2.0, loud: 2.0);

        var score = StyleGenerator.SectionLoudness(envelope, [1_000, 10_000, 19_000]);

        Assert.That(score, Is.All.EqualTo(0f));
    }
}
