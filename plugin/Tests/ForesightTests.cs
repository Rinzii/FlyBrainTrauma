using System;
using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class ForesightTests
{
    private static readonly Prospect Reliable = new(3, 7, 0.7f, 5f, 5f, 0f, Skilled: true);
    private static readonly Prospect Hopeless = new(9, 21, 0.7f, 5f, -5f, 0f);

    private static Foresight Experienced(ulong seed, int rounds, bool learn = true)
    {
        var foresight = new Foresight(seed);
        ulong update = 0;
        for (int round = 0; round < rounds; ++round)
        {
            foresight.Begin(Reliable, update);
            foresight.Finish(true, update += 420, learn);
            foresight.Begin(Hopeless, update);
            foresight.Finish(false, update += 1200, learn);
        }

        return foresight;
    }

    private static float[] Advice(Foresight foresight, params Prospect[] prospects)
    {
        var shifts = new float[prospects.Length];
        foresight.Advise(prospects, shifts);
        return shifts;
    }

    [Theory]
    [InlineData(1ul)]
    [InlineData(2ul)]
    [InlineData(3ul)]
    [InlineData(4ul)]
    public void LearnsWhichJobsWorkOut(ulong seed)
    {
        var foresight = Experienced(seed, 20);
        Assert.True(foresight.Chance(Reliable) > 0.8f);
        Assert.True(foresight.Chance(Hopeless) < 0.2f);

        float[] shifts = Advice(foresight, Reliable, Hopeless);
        Assert.InRange(shifts[0], 0.03f, 0.1f);
        Assert.InRange(shifts[1], -0.1f, -0.03f);
    }

    [Fact]
    public void NearlyEqualJobsGetNearlyEqualAdvice()
    {
        float[] shifts = Advice(Experienced(1, 40), Reliable, Reliable with { Distance = 6f, X = 6f });
        Assert.InRange(MathF.Abs(shifts[0] - shifts[1]), 0f, 0.02f);
    }

    [Fact]
    public void AdviceStaysSmallHoweverMuchAJobIsWorth()
    {
        float[] shifts = Advice(Experienced(1, 40), Reliable with { Worth = 50f }, Hopeless);
        Assert.InRange(shifts[0], 0.03f, 0.1f);
        Assert.InRange(shifts[1], -0.1f, -0.03f);
    }

    [Fact]
    public void HasNoSayBeforeItHasSeenResults()
    {
        var foresight = Experienced(1, 2);
        Assert.Equal(4, foresight.Outcomes);
        Assert.Equal(0f, foresight.Trust);
        Assert.All(Advice(foresight, Reliable, Hopeless), static shift => Assert.Equal(0f, shift));
    }

    [Fact]
    public void FrozenLearningKeepsNoResults()
    {
        var frozen = Experienced(1, 20, learn: false);
        Assert.Equal(0, frozen.Outcomes);
        Assert.Equal(new Foresight(1).Chance(Reliable), frozen.Chance(Reliable));
    }

    [Fact]
    public void AnAbandonedJobTeachesNothing()
    {
        var foresight = new Foresight(1);
        foresight.Begin(Reliable, 0);
        foresight.Abandon();
        foresight.Finish(true, 300);
        Assert.Equal(0, foresight.Outcomes);
    }

    [Fact]
    public void LearnsHowLongAJobTakes()
    {
        var foresight = new Foresight(1);
        var job = Reliable with { Distance = 0f };
        for (int round = 0; round < 10; ++round)
        {
            foresight.Begin(job, 0);
            foresight.Finish(true, 1200);
        }

        Assert.InRange(foresight.Seconds(job.Kind), 17f, 21f);
    }

    [Fact]
    public void PrefersAJobThatLeadsToTheNextOne()
    {
        Prospect clustered = Reliable with { Worth = 0.8f };
        Prospect neighbor = clustered with { Distance = 6f, X = 6f };
        Prospect remote = clustered with { X = -5f };
        float[] shifts = Advice(Experienced(1, 10), clustered, neighbor, remote);
        Assert.True(shifts[0] > shifts[2]);
        Assert.True(shifts[0] > 0f);
    }

    [Fact]
    public void TheSameHistoryGivesTheSameAdvice() =>
        Assert.Equal(Advice(Experienced(5, 12), Reliable, Hopeless), Advice(Experienced(5, 12), Reliable, Hopeless));

    [Theory]
    [InlineData(0f, 0.5f)]
    [InlineData(1.96f, 0.975f)]
    [InlineData(-1f, 0.158655f)]
    [InlineData(-3f, 0.00135f)]
    public void TheNormalCurveIsAccurate(float x, float expected) => Assert.InRange(Foresight.Normal(x), expected - 1e-4f, expected + 1e-4f);
}
