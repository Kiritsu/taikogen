using NUnit.Framework;
using TaikoMapper.Ml.Inference;

namespace TaikoMapper.Ml.Tests.Inference;

public class TaikoDifficultyNamesTests
{
    [TestCase(1.5, "Kantan")]
    [TestCase(2.0, "Futsuu")]
    [TestCase(2.69, "Futsuu")]
    [TestCase(2.7, "Muzukashii")]
    [TestCase(4.0, "Oni")]
    [TestCase(5.3, "Inner Oni")]
    [TestCase(6.5, "Ura Oni")]
    [TestCase(9.0, "Ura Oni")]
    public void Names_a_difficulty_by_its_stars(double stars, string expected) =>
        Assert.That(TaikoDifficultyNames.ForStars(stars), Is.EqualTo(expected));

    [Test]
    public void Keeps_given_names_and_names_the_rest()
    {
        var names = TaikoDifficultyNames.Resolve([new(2.5), new(4.8, " Hard "), new(6.0)]);

        Assert.That(names, Is.EqualTo(new[] { "Futsuu", "Hard", "Inner Oni" }));
    }

    [Test]
    public void Generated_names_that_collide_get_their_target_appended()
    {
        var names = TaikoDifficultyNames.Resolve([new(4.2), new(4.9), new(4.5), new(3.0, "Oni")]);

        Assert.That(names, Is.EqualTo(new[] { "Oni 4.2", "Oni 4.9", "Oni 4.5", "Oni" }));
    }

    [Test]
    public void Two_given_names_that_clash_are_an_error() =>
        Assert.Throws<ArgumentException>(() => TaikoDifficultyNames.Resolve([new(3.0, "Oni"), new(5.0, "oni")]));
}
