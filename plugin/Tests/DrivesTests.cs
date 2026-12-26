using System;
using System.Linq;
using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class DrivesTests
{
    [Fact]
    public void TemperamentComesFromTheSeed()
    {
        var first = new Drives(401);
        var same = new Drives(401);
        Assert.Equal((first.Boldness, first.Curiosity, first.Warmth, first.Diligence), (same.Boldness, same.Curiosity, same.Warmth, same.Diligence));
        Assert.True(Enumerable.Range(1, 32).Select(static seed => new Drives((ulong)seed).Boldness).Distinct().Count() > 16);
    }

    [Fact]
    public void RoundsTireAFlyAndALazyOneSooner()
    {
        var flies = Enumerable.Range(1, 200).Select(static seed => new Drives((ulong)seed)).OrderBy(static fly => fly.Diligence).ToArray();
        var (lazy, keen) = (flies[0], flies[^1]);
        Assert.True(lazy.Weigh(Motive.Rest) > keen.Weigh(Motive.Rest));
        lazy.Pass(120f, working: false, accompanied: true, roving: true);
        keen.Pass(120f, working: false, accompanied: true, roving: true);
        Assert.True(lazy.Fatigue > keen.Fatigue && keen.Fatigue > 0.2f);
        Assert.True(lazy.Weigh(Motive.Rest) > lazy.Weigh(Motive.Explore));
        lazy.Enjoy(new Savor(Rest: 0.5f), 60f);
        lazy.Pass(60f, working: false, accompanied: true);
        Assert.True(lazy.Fatigue < 0.1f);
    }

    [Fact]
    public void ACravingWeighsOnAFlyUntilItIsEased()
    {
        var drives = new Drives(7);
        float content = drives.Unease;
        float calm = drives.Weigh(Motive.Leisure);
        drives.Crave(0.8f);
        Assert.Equal(content + 0.8f, drives.Unease, 3);
        Assert.True(drives.Weigh(Motive.Leisure) > calm);
        Assert.True(drives.Enjoy(new Savor(Relief: 0.05f), 10f) > 0.4f);
        Assert.Equal(0.3f, drives.Craving, 3);
        drives.Crave(float.NaN);
        Assert.Equal(0f, drives.Craving);
        drives.Crave(9f);
        Assert.Equal(1f, drives.Craving);
    }

    [Fact]
    public void DreadOvertakesTheFightOnlyWhenBadlyHurt()
    {
        const float duel = 0.9f;
        const float scuffle = 0.65f;
        const float helm = 0.85f;
        Assert.InRange(Drives.Dread(0.5f, fighter: true, outmatched: false), 0f, duel - 0.4f);
        Assert.InRange(Drives.Dread(0.25f, fighter: true, outmatched: false), duel, 1f);
        Assert.InRange(Drives.Dread(0.5f, fighter: false, outmatched: false), 0f, scuffle);
        Assert.InRange(Drives.Dread(0.35f, fighter: false, outmatched: false), helm, 1f);
        Assert.Equal(1f, Drives.Dread(-0.4f, fighter: true, outmatched: true));
    }

    [Fact]
    public void NoDriveCanSilenceOrDominateAnOffer()
    {
        for (ulong seed = 1; seed <= 64; ++seed)
        {
            foreach (bool working in new[] { false, true })
            {
                var drives = new Drives(seed);
                drives.Pass(10_000f, working, accompanied: working);
                drives.Frighten(50f);
                Assert.InRange(drives.Alarm, 0f, 1f);
                Assert.InRange(drives.Fatigue, 0f, 1f);
                Assert.InRange(drives.Solitude, 0f, 1f);
                Assert.InRange(drives.Boredom, 0f, 1f);
                foreach (Motive motive in Enum.GetValues<Motive>())
                {
                    Assert.InRange(drives.Weigh(motive), 0.5f, 1.5f);
                }
            }
        }
    }

    [Fact]
    public void FearRaisesFlightAndNeverRaisesFighting()
    {
        for (ulong seed = 1; seed <= 32; ++seed)
        {
            var drives = new Drives(seed);
            float flight = drives.Weigh(Motive.Flee);
            float fight = drives.Weigh(Motive.Fight);
            drives.Frighten(0.9f);
            Assert.True(drives.Weigh(Motive.Flee) > flight);
            Assert.True(drives.Weigh(Motive.Fight) <= fight);
        }
    }

    [Fact]
    public void FearSpreadsBetweenCrewmatesAndStillFades()
    {
        Drives[] crew = [new(1), new(2), new(3)];
        crew[0].Frighten(1f);
        crew[1].Overhear(crew[0].Alarm);
        Assert.True(crew[1].Alarm > 0f);
        Assert.True(crew[1].Alarm < crew[0].Alarm);

        for (int step = 0; step < 600; ++step)
        {
            foreach (var listener in crew)
            {
                foreach (var speaker in crew)
                {
                    listener.Overhear(speaker.Alarm);
                }

                listener.Pass(0.1f, working: false, accompanied: true);
            }
        }

        Assert.All(crew, static member => Assert.True(member.Alarm < 0.02f));
    }

    [Fact]
    public void BoredomGrowsIdleAndADiscoveryEasesItByHowNewItIs()
    {
        var drives = new Drives(1);
        float settled = drives.Weigh(Motive.Explore);
        drives.Pass(60f, working: false, accompanied: false);
        Assert.True(drives.Boredom > 0.5f);
        Assert.True(drives.Weigh(Motive.Explore) > settled);
        float bored = drives.Boredom;
        drives.Discover(0f);
        Assert.Equal(bored, drives.Boredom);
        drives.Discover(1f);
        Assert.InRange(drives.Boredom, 0.01f, bored - 0.1f);
    }

    [Fact]
    public void WorkEasesBoredomGradually()
    {
        var drives = new Drives(1);
        drives.Pass(90f, working: false, accompanied: false);
        drives.Pass(3f, working: true, accompanied: false);
        Assert.InRange(drives.Boredom, 0.5f, 0.99f);
        drives.Pass(60f, working: true, accompanied: false);
        Assert.Equal(0f, drives.Boredom);
    }

    [Fact]
    public void EachFeelingIsEasedOnlyByItsOwnRelief()
    {
        var drives = new Drives(5);
        drives.Pass(5_000f, working: false, accompanied: false);
        drives.Pass(200f, working: true, accompanied: false);
        drives.Pass(40f, working: false, accompanied: false);
        var felt = (drives.Boredom, drives.Solitude, drives.Fatigue, drives.Hunger);
        Assert.True(felt.Boredom > 0f && felt.Solitude > 0f && felt.Fatigue > 0f && felt.Hunger > 0f);

        Assert.True(drives.Enjoy(new Savor(Novelty: 1f, Vivid: 1f), 2f) > 0f);
        Assert.True(drives.Boredom < felt.Boredom);
        Assert.Equal((felt.Solitude, felt.Fatigue, felt.Hunger), (drives.Solitude, drives.Fatigue, drives.Hunger));

        Assert.True(drives.Enjoy(new Savor(Company: 1f), 2f) > 0f);
        Assert.True(drives.Solitude < felt.Solitude);
        Assert.True(drives.Enjoy(new Savor(Rest: 1f), 2f) > 0f);
        Assert.True(drives.Fatigue < felt.Fatigue);
        Assert.True(drives.Enjoy(new Savor(Food: 0.2f), 1f) > 0f);
        Assert.True(drives.Hunger < felt.Hunger);
    }

    [Fact]
    public void NothingIsEasedWhenNothingIsFelt()
    {
        var drives = new Drives(5);
        Assert.Equal(0f, drives.Enjoy(new Savor(1f, 1f, 1f, 1f, 1f), 10f));
        Assert.Equal(0f, drives.Unease);
    }

    [Fact]
    public void AScareIsNeitherTheFaultNorTheMeritOfAPastime()
    {
        Drives[] flies = [new(5), new(5)];
        var usual = new Regard();
        var shaken = new Regard();
        for (int slice = 0; slice < 12; ++slice)
        {
            var before = Array.ConvertAll(flies, static fly => fly.Unease);
            if (slice == 6)
            {
                flies[1].Frighten(0.9f);
            }

            Assert.All(flies, static fly => fly.Pass(Regard.SliceSeconds, working: false, accompanied: true));
            Assert.Equal(usual.Weigh(1, before[0] - flies[0].Unease, Regard.SliceSeconds), shaken.Weigh(1, before[1] - flies[1].Unease, Regard.SliceSeconds));
        }
    }

    [Fact]
    public void AnyStrongFeelingMakesLeisureMoreAppealingAndFearLess()
    {
        var drives = new Drives(3);
        float calm = drives.Weigh(Motive.Leisure);
        drives.Pass(60f, working: false, accompanied: false);
        float restless = drives.Weigh(Motive.Leisure);
        Assert.True(restless > calm);
        drives.Frighten(1f);
        Assert.True(drives.Weigh(Motive.Leisure) < restless);
    }
}
