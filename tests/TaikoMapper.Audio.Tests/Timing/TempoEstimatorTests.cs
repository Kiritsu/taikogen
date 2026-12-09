using NUnit.Framework;
using TaikoMapper.Audio.Onsets;
using TaikoMapper.Audio.Timing;

namespace TaikoMapper.Audio.Tests.Timing;

public class TempoEstimatorTests
{
    private const int SampleRate = 44100;
    private const int HopSize = 256;
    private const int FrameSize = 1024;

    /// <summary>
    /// A 3+3+2 figure in eighth notes (accents on eighths 0, 3 and 6 of each four-beat bar) over quiet eighths: one
    /// and a half beats apart is the strongest single lag, but only the beat itself keeps lining up bar after bar.
    /// </summary>
    private static OnsetEnvelope ThreeThreeTwo(double bpm, int frames)
    {
        var eighth = 60.0 * SampleRate / HopSize / bpm / 2.0;
        var flux = new double[frames];
        for (var k = 0; k * eighth < frames - 1; k++)
            flux[(int)Math.Round(k * eighth)] = k % 8 is 0 or 3 or 6 ? 1.0 : 0.2;
        return new OnsetEnvelope(flux, SampleRate, HopSize, FrameSize);
    }

    [Test]
    public void A_dotted_figure_is_read_at_its_beat_not_two_thirds_of_it()
    {
        var odf = ThreeThreeTwo(bpm: 210.0, frames: 6891); // ~40 s

        var unchecked_ = new TempoEstimator(ratioCheckBeats: 0).Estimate(odf).Bpm;
        var checked_ = new TempoEstimator().Estimate(odf).Bpm;

        Assert.Multiple(() =>
        {
            Assert.That(unchecked_, Is.EqualTo(140.0).Within(1.0), "one lag alone reads the dotted quarter");
            Assert.That(checked_, Is.EqualTo(210.0).Within(1.0), "eight beats of evidence read the beat");
        });
    }
}
