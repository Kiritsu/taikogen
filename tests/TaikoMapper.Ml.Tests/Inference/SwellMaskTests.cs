using NUnit.Framework;
using TaikoMapper.Ml.Inference;
using TaikoMapper.Ml.Representation;

namespace TaikoMapper.Ml.Tests.Inference;

/// <summary>Where a swell may be: only over calm audio, ending before the music picks up.</summary>
public class SwellMaskTests
{
    private const int TicksPerBeat = 4;

    private static bool MayStart(bool[]? row) => row is null || row[(int)TaikoToken.Swell];

    private static bool MayHold(bool[]? row) => row is null || row[(int)TaikoToken.SwellHold];

    /// <summary>Silence, then <paramref name="busyBeats"/> beats of onsets, then silence again.</summary>
    private static float[] CalmBusyCalm(int calmBeats, int busyBeats)
    {
        var strength = new float[(2 * calmBeats + busyBeats) * TicksPerBeat];
        for (var t = calmBeats * TicksPerBeat; t < (calmBeats + busyBeats) * TicksPerBeat; t++)
            strength[t] = 1f;
        return strength;
    }

    [Test]
    public void Activity_is_the_onset_strength_around_a_tick_against_the_songs_mean()
    {
        // Mean 2; ±½ beat is ±2 ticks.
        float[] strength = [0, 0, 0, 0, 0, 0, 4, 4, 4, 4, 4, 4];

        var activity = SwellMask.Activity(strength, TicksPerBeat);

        Assert.Multiple(() =>
        {
            Assert.That(activity[0], Is.Zero);
            Assert.That(activity[8], Is.EqualTo(2.0).Within(1e-9), "all five around it are 4: twice the mean");
            Assert.That(activity[5], Is.EqualTo(0.8).Within(1e-9), "two of five are 4: 1.6, 0.8 of the mean");
            Assert.That(activity[11], Is.EqualTo(2.0).Within(1e-9), "at the end, only the ticks there are");
            Assert.That(SwellMask.Activity(new float[12], TicksPerBeat), Is.All.Zero, "a silent song");
        });
    }

    [Test]
    public void No_swell_starts_or_goes_on_where_the_song_is_busy()
    {
        var strength = CalmBusyCalm(calmBeats: 8, busyBeats: 4);
        var activity = SwellMask.Activity(strength, TicksPerBeat);

        var rows = SwellMask.Build(strength, TicksPerBeat);

        var busy = Enumerable.Range(0, rows.Length).Where(t => activity[t] >= SwellMask.CalmThreshold).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(busy, Is.Not.Empty);
            Assert.That(busy.Select(t => MayStart(rows[t]) || MayHold(rows[t])), Is.All.False);
            Assert.That(rows[0], Is.Null, "the calm before it: a swell may start and go on");
        });
    }

    [Test]
    public void A_swell_ends_half_a_beat_before_the_music_picks_up_and_starts_only_if_it_can_last()
    {
        var strength = CalmBusyCalm(calmBeats: 8, busyBeats: 4);
        var activity = SwellMask.Activity(strength, TicksPerBeat);
        var firstBusy = Array.FindIndex(activity, a => a >= 0.6);

        var rows = SwellMask.Build(strength, TicksPerBeat, calmThreshold: 0.6, minBeats: 0.5, leadBeats: 0.5);

        // Half a beat is 2 ticks: the 2 calm ticks before the music can't hold a swell; the 2 before those can hold one
        // but are too close to start one (it couldn't last half a beat).
        Assert.Multiple(() =>
        {
            Assert.That(firstBusy, Is.GreaterThan(10), "precondition: calm first");
            Assert.That(MayHold(rows[firstBusy - 1]) || MayHold(rows[firstBusy - 2]), Is.False);
            Assert.That(MayStart(rows[firstBusy - 1]) || MayStart(rows[firstBusy - 2]), Is.False);
            Assert.That(MayHold(rows[firstBusy - 3]) && MayHold(rows[firstBusy - 4]), Is.True);
            Assert.That(MayStart(rows[firstBusy - 3]) || MayStart(rows[firstBusy - 4]), Is.False);
            Assert.That(rows[firstBusy - 5], Is.Null);
        });
    }

    [Test]
    public void A_silent_song_allows_swells_except_too_near_its_end()
    {
        var rows = SwellMask.Build(new float[40], TicksPerBeat, minBeats: 0.5, leadBeats: 0.5);

        Assert.Multiple(() =>
        {
            Assert.That(rows[..^4], Is.All.Null);
            Assert.That(rows[^4..].Select(MayStart), Is.All.False);
        });
    }

    [Test]
    public void Rows_are_shared_between_ticks()
    {
        var rows = SwellMask.Build(CalmBusyCalm(calmBeats: 8, busyBeats: 4), TicksPerBeat);

        Assert.That(rows.Where(r => r is not null).Distinct().Count(), Is.EqualTo(2), "one row forbidding the start, one forbidding the swell");
    }
}
