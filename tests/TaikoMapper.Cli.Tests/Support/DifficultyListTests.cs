using NUnit.Framework;
using TaikoMapper.Cli.Support;
using TaikoMapper.Ml.Inference;

namespace TaikoMapper.Cli.Tests.Support;

public class DifficultyListTests
{
    [Test]
    public void A_single_star_rating_is_one_unnamed_difficulty() =>
        Assert.That(DifficultyList.Parse("5.2"), Is.EqualTo(new[] { new DifficultyRequest(5.2) }));

    [Test]
    public void A_list_mixes_named_and_unnamed_difficulties()
    {
        var parsed = DifficultyList.Parse("Futsuu=2.5, Inner Oni=5.6,6");

        Assert.That(parsed, Is.EqualTo(new[]
        {
            new DifficultyRequest(2.5, "Futsuu"),
            new DifficultyRequest(5.6, "Inner Oni"),
            new DifficultyRequest(6.0),
        }));
    }

    [TestCase("")]
    [TestCase(" , ")]
    [TestCase("hard")]
    [TestCase("Oni=")]
    [TestCase("=4.5")]
    [TestCase("0")]
    [TestCase("-2")]
    [TestCase("NaN")]
    public void Rejects_what_is_not_a_star_rating(string spec) =>
        Assert.Throws<ArgumentException>(() => DifficultyList.Parse(spec));
}
