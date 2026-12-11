using NUnit.Framework;
using TaikoMapper.Ml.Inference;

namespace TaikoMapper.Ml.Tests.Inference;

public class SettingsByStarsTests
{
    // What the corpus's human maps have around these ratings (median OD / HP): 4 / 7 at 2.5 stars, 6 / 6 at 4.5–5,
    // 7 / 5.5 at 7, 7.5–8 / 5 at 8–8.5.
    [TestCase(2.5, 4.0, 7.0)]
    [TestCase(4.8, 6.0, 6.0)]
    [TestCase(7.0, 7.0, 5.5)]
    [TestCase(8.0, 7.5, 5.0)]
    public void A_difficulty_gets_the_OD_and_HP_human_maps_of_its_rating_have(double stars, double od, double hp)
    {
        var settings = SettingsByStars.For(stars);

        Assert.Multiple(() =>
        {
            Assert.That(settings.OverallDifficulty, Is.EqualTo(od));
            Assert.That(settings.DrainRate, Is.EqualTo(hp));
            Assert.That(settings.SliderMultiplier, Is.EqualTo(1.4));
        });
    }

    [Test]
    public void OD_rises_and_HP_falls_with_the_rating_in_halves()
    {
        var all = Enumerable.Range(0, 121).Select(i => SettingsByStars.For(i * 0.1)).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(all.Select(s => s.OverallDifficulty), Is.Ordered);
            Assert.That(all.Select(s => s.DrainRate), Is.Ordered.Descending);
            Assert.That(all.SelectMany(s => new[] { s.OverallDifficulty, s.DrainRate }).All(v => v * 2 == Math.Round(v * 2)), "whole or halves");
            Assert.That(all.Select(s => s.OverallDifficulty), Is.All.InRange(3.0, 9.0));
            Assert.That(all.Select(s => s.DrainRate), Is.All.InRange(4.0, 8.5));
        });
    }

    [Test]
    public void A_rating_that_is_not_a_number_is_refused() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => SettingsByStars.For(double.NaN));
}
