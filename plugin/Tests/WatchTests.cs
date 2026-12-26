using System;
using System.Linq;
using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class WatchTests
{
    private const float Step = 0.25f;

    [Theory]
    [InlineData(Duty.Air | Duty.Escape | Duty.Fight | Duty.Order, Duty.Air)]
    [InlineData(Duty.Escape | Duty.Fight | Duty.Order | Duty.Work, Duty.Escape)]
    [InlineData(Duty.Order | Duty.Guns | Duty.Helm | Duty.Work, Duty.Order)]
    [InlineData(Duty.Order | Duty.Relief, Duty.Order)]
    [InlineData(Duty.Work | Duty.Relief | Duty.Routine, Duty.Guns | Duty.Helm | Duty.Work | Duty.Search)]
    [InlineData(Duty.Relief | Duty.Routine | Duty.Spare, Duty.Relief | Duty.Routine)]
    [InlineData(Duty.Routine | Duty.Spare, Duty.Routine)]
    [InlineData(Duty.Spare, Duty.Spare)]
    [InlineData(Duty.None, Duty.Spare)]
    public void TheMostSeriousNeedIsPutToTheBrainFirst(Duty needs, Duty open)
    {
        foreach (Post post in Enum.GetValues<Post>())
        {
            Assert.Equal(open, new Watch(post).Stand(needs, Step));
        }
    }

    [Theory]
    [InlineData(Duty.Fight)]
    [InlineData(Duty.Breach)]
    [InlineData(Duty.Hazard)]
    [InlineData(Duty.Casualty)]
    [InlineData(Duty.Shelter)]
    public void AnEmergencyComesBeforeOrdersAndLeavesEveryEmergencyToTheBrain(Duty emergency)
    {
        foreach (Post post in Enum.GetValues<Post>())
        {
            Duty open = new Watch(post).Stand(emergency | Duty.Order | Duty.Guns | Duty.Helm | Duty.Work, Step);
            Assert.Equal(Duty.Shelter | Duty.Fight | Duty.Casualty | Duty.Hazard | Duty.Breach, open);
        }
    }

    [Theory]
    [InlineData(Post.Security, Duty.Guns, false)]
    [InlineData(Post.Captain, Duty.Helm, true)]
    [InlineData(Post.Security, Duty.Helm, false)]
    [InlineData(Post.Captain, Duty.Guns, false)]
    [InlineData(Post.Mechanic, Duty.Guns, false)]
    [InlineData(Post.Medic, Duty.Guns, false)]
    [InlineData(Post.Hand, Duty.Helm, false)]
    public void ABreachPullsSecurityOffTheGunsButNotTheCaptainOffTheHelm(Post post, Duty station, bool kept)
    {
        Duty open = new Watch(post).Stand(Duty.Breach | station, Step);
        Assert.True(open.HasFlag(Duty.Breach));
        Assert.Equal(kept, open.HasFlag(station));
    }

    [Fact]
    public void SecurityKeepsTheGunsThroughAFightWithoutABreach()
    {
        Assert.True(new Watch(Post.Security).Stand(Duty.Fight | Duty.Guns, Step).HasFlag(Duty.Guns));
        Assert.False(new Watch(Post.Mechanic).Stand(Duty.Fight | Duty.Relief, Step).HasFlag(Duty.Relief));
    }

    [Fact]
    public void EveryNeedCanReachTheBrain()
    {
        foreach (Post post in Enum.GetValues<Post>())
        {
            foreach (Duty duty in Enum.GetValues<Duty>().Where(duty => duty != Duty.None))
            {
                Assert.True(new Watch(post).Stand(duty, Step).HasFlag(duty), $"{post} never offers {duty}");
            }
        }
    }

    [Fact]
    public void SecuritySearchesForAWhileAfterAFight()
    {
        var watch = new Watch(Post.Security);
        watch.Stand(Duty.Work, Step);
        Assert.False(watch.Sweeping);

        watch.Stand(Duty.Fight | Duty.Work, Step);
        Assert.Equal("watch > alarm > contain", watch.Stage);
        Assert.True(watch.Sweeping);

        Duty open = watch.Stand(Duty.Search | Duty.Work, Step);
        Assert.Equal("watch > station > sweep", watch.Stage);
        Assert.True(open.HasFlag(Duty.Search | Duty.Work));

        watch.Stand(Duty.Search | Duty.Work, Watch.SweepSeconds);
        Assert.False(watch.Sweeping);
        Assert.Equal("watch > station > work", watch.Stage);
    }

    [Fact]
    public void OnlySecuritySweeps()
    {
        foreach (Post post in Enum.GetValues<Post>().Where(post => post != Post.Security))
        {
            var watch = new Watch(post);
            watch.Stand(Duty.Fight, Step);
            Assert.False(watch.Sweeping);
        }
    }

    [Fact]
    public void AnAlarmThatPassesGivesBackTheOrders()
    {
        var watch = new Watch(Post.Mechanic);
        watch.Stand(Duty.Breach | Duty.Order, Step);
        Assert.Equal("watch > alarm > contain", watch.Stage);
        Assert.Equal(Duty.Order, watch.Stand(Duty.Order | Duty.Work, Step));
        Assert.Equal("watch > orders", watch.Stage);
    }
}
