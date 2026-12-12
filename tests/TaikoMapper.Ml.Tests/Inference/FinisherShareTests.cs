using NUnit.Framework;
using TaikoMapper.Ml.Inference;
using TaikoMapper.Ml.Representation;

namespace TaikoMapper.Ml.Tests.Inference;

public class FinisherShareTests
{
    private const int Vocab = TaikoTokens.Count;

    private const TaikoToken O = TaikoToken.None;
    private const TaikoToken D = TaikoToken.Don;
    private const TaikoToken K = TaikoToken.Kat;
    private const TaikoToken BD = TaikoToken.LargeDon;
    private const TaikoToken BK = TaikoToken.LargeKat;

    /// <summary>Per tick the model's chance that a hit there is big, the same for either colour.</summary>
    private static float[] Probabilities(params float[] bigChance)
    {
        var p = new float[bigChance.Length * Vocab];
        for (var t = 0; t < bigChance.Length; t++)
        {
            p[t * Vocab + (int)TaikoToken.LargeDon] = p[t * Vocab + (int)TaikoToken.LargeKat] = 0.5f * bigChance[t];
            p[t * Vocab + (int)TaikoToken.Don] = p[t * Vocab + (int)TaikoToken.Kat] = 0.5f * (1 - bigChance[t]);
        }
        return p;
    }

    //                                                      0    1    2    3    4    5    6
    private static readonly TaikoToken[] Chart = [BD, D, BK, K, BD, D, TaikoToken.DrumRoll];
    private static readonly float[] BigChance = [0.5f, 0.2f, 0.1f, 0.6f, 0.3f, 0.4f, 0.9f];

    [Test]
    public void The_share_counts_hits_only() =>
        Assert.That(FinisherShare.Of(Chart), Is.EqualTo(0.5));

    [Test]
    public void Too_many_finishers_lose_those_the_model_found_least_likely_to_be_big() =>
        Assert.That(FinisherShare.Match(Chart, 1.0 / 6, Probabilities(BigChance), Vocab),
            Is.EqualTo(new[] { BD, D, K, K, D, D, TaikoToken.DrumRoll }));

    [Test]
    public void Too_few_finishers_gain_where_the_model_found_a_big_hit_likeliest() =>
        Assert.That(FinisherShare.Match(Chart, 4.0 / 6, Probabilities(BigChance), Vocab),
            Is.EqualTo(new[] { BD, D, BK, BK, BD, D, TaikoToken.DrumRoll }));

    [Test]
    public void The_right_share_is_left_as_it_is() =>
        Assert.That(FinisherShare.Match(Chart, 0.5, Probabilities(BigChance), Vocab), Is.EqualTo(Chart));

    [Test]
    public void A_chart_without_hits_is_left_as_it_is() =>
        Assert.That(FinisherShare.Match([O, O], 0.3, Probabilities(0f, 0f), Vocab), Is.EqualTo(new[] { O, O }));

    [TestCase(-0.1)]
    [TestCase(1.1)]
    [TestCase(double.NaN)]
    public void The_share_is_between_zero_and_one(double share) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => FinisherShare.Match(Chart, share, Probabilities(BigChance), Vocab));
}
