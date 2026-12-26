using System.Linq;
using Xunit;
using Hope = (string Item, string Seller, int Price, int Times, bool Wished);

namespace FlyBrainTrauma.Tests;

public sealed class ThriftTests
{
    [Fact]
    public void ABiggerBiteOutOfThePursePullsLess()
    {
        Assert.True(Thrift.Buy(10, 100) > Thrift.Buy(60, 100));
        Assert.True(Thrift.Buy(100, 100) > 0f);
        Assert.Equal(0f, Thrift.Buy(101, 100));
        Assert.Equal(1f, Thrift.Buy(0, 0));
    }

    [Fact]
    public void SavingUpHoldsBackWhatWouldSetItBack()
    {
        Assert.True(Thrift.Buy(30, 40, saving: 50) < 0.5f * Thrift.Buy(30, 40));
        Assert.Equal(0f, Thrift.Buy(40, 40, saving: 40));
        Assert.Equal(Thrift.Buy(30, 400), Thrift.Buy(30, 400, saving: 50));
        Assert.True(Thrift.Buy(5, 40, saving: 50) > Thrift.Buy(30, 40, saving: 50));
    }

    [Fact]
    public void AWishPullsHardestOnceItCanBePaidFor()
    {
        Assert.Equal(0f, Thrift.Fulfill(50, 49));
        Assert.True(Thrift.Fulfill(50, 50) > Thrift.Buy(1, 1000));
    }

    [Fact]
    public void OnlySomethingOutOfReachAndSeenBeforeIsWished()
    {
        Assert.Equal(0f, Thrift.Want(50, 50, 5, wishing: false));
        Assert.Equal(0f, Thrift.Want(50, 40, 1, wishing: false));
        Assert.True(Thrift.Want(50, 40, 2, wishing: false) > Thrift.Want(500, 40, 2, wishing: false));
        Assert.True(Thrift.Want(50, 40, 4, wishing: false) > Thrift.Want(50, 40, 2, wishing: false));
        Assert.True(Thrift.Want(500, 0, 2, wishing: false) > 0f);
        Assert.True(Thrift.Want(50, 40, 2, wishing: true) < Thrift.Want(50, 40, 2, wishing: false));
    }

    [Fact]
    public void SeeingSomethingAgainMakesItFamiliarAndTracksItsPrice()
    {
        var known = Hopes.Note([], "guitar", "merchantoutpost", 50, again: true);
        known = Hopes.Note(known, "guitar", "merchantoutpost", 50, again: false);
        Assert.Equal(1, Hopes.Find(known, "guitar")!.Value.Times);
        known = Hopes.Note(known, "guitar", "merchantcity", 45, again: true);
        Assert.Equal(("guitar", "merchantcity", 45, 2, false), Assert.Single(known));
    }

    [Fact]
    public void AFlyHoldsOneWishAndKeepsItWhenItsMemoryFills()
    {
        var known = Hopes.Note([], "guitar", "merchantoutpost", 50, again: true);
        known = Hopes.Wish(known, "guitar");
        for (int i = 0; i < 2 * Hopes.Capacity; ++i)
        {
            known = Hopes.Note(known, $"hat{i}", "merchantoutpost", 75, again: true);
        }

        Assert.Equal(Hopes.Capacity, known.Length);
        Assert.Equal("guitar", Hopes.Wished(known)!.Value.Item);
        Assert.Equal("guitar", Hopes.Talk(known)!.Value.Item);

        known = Hopes.Wish(known, known.Last().Item);
        Assert.Single(known, static hope => hope.Wished);
        Assert.NotEqual("guitar", Hopes.Wished(known)!.Value.Item);
        known = Hopes.Drop(known, Hopes.Wished(known)!.Value.Item);
        Assert.Null(Hopes.Wished(known));
    }

    [Fact]
    public void WishingForSomethingForgottenKeepsTheOldWish()
    {
        var known = Hopes.Wish(Hopes.Note([], "guitar", "merchantoutpost", 50, again: true), "guitar");
        known = Hopes.Wish(known, "turban");
        Assert.Equal("guitar", Hopes.Wished(known)?.Item);
    }

    [Fact]
    public void AnEmptyMemoryHasNothingToTalkAbout()
    {
        Hope[] nothing = [];
        Assert.Null(Hopes.Talk(nothing));
        Assert.Null(Hopes.Wished(nothing));
        Assert.Null(Hopes.Find(nothing, "guitar"));
    }
}
