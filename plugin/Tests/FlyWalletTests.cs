using System;
using System.Linq;
using System.Runtime.Loader;
using System.Xml.Linq;
using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class FlyWalletTests
{
    private const string Crew = "<session><bots><Character name='Ana'/><Character name='Sol'/></bots></session>";

    [Fact]
    public void EachFlyKeepsItsMoneyThroughASave()
    {
        var roster = new BrainRoster();
        var ana = new object();
        var sol = new object();
        var save = XElement.Parse(Crew);
        roster.Keep(ana, 340);
        roster.Campaign(new object(), save, [(ana, "Ana", false), (sol, "Sol", false)], false);

        var loaded = new BrainRoster();
        var returnedAna = new object();
        var returnedSol = new object();
        loaded.Campaign(new object(), save, [(returnedAna, "Ana", false), (returnedSol, "Sol", false)], true);
        Assert.Equal(340, loaded.Money(returnedAna));
        Assert.Null(loaded.Money(returnedSol));
    }

    [Fact]
    public void WhatAFlyWishesForSurvivesASave()
    {
        var roster = new BrainRoster();
        var ana = new object();
        var sol = new object();
        var save = XElement.Parse(Crew);
        roster.Remember(ana, [("guitar", "merchantoutpost", 50, 3, true), ("turban", "merchantcity", 75, 1, false)]);
        roster.Campaign(new object(), save, [(ana, "Ana", false), (sol, "Sol", false)], false);
        roster.Campaign(new object(), save, [(ana, "Ana", false), (sol, "Sol", false)], false);

        var loaded = new BrainRoster();
        var returnedAna = new object();
        var returnedSol = new object();
        loaded.Campaign(new object(), save, [(returnedAna, "Ana", false), (returnedSol, "Sol", false)], true);
        Assert.Equal(roster.Hopes(ana), loaded.Hopes(returnedAna));
        Assert.Equal(2, loaded.Hopes(returnedAna).Length);
        Assert.Empty(loaded.Hopes(returnedSol));
    }

    [Fact]
    public void AnEmptyWalletIsStillAFlysWallet()
    {
        var roster = new BrainRoster();
        var ana = new object();
        Assert.Null(roster.Money(ana));
        roster.Keep(ana, 0);
        Assert.Equal(0, roster.Money(ana));

        var save = XElement.Parse("<session><bots><Character name='Ana'/></bots></session>");
        roster.Campaign(new object(), save, [(ana, "Ana", false)], false);
        var returned = new object();
        new BrainRoster().Campaign(new object(), save, [(returned, "Ana", false)], true);
        Assert.Equal(0, new BrainRoster().Money(returned));
    }

    [Fact]
    public void ReloadingAnEarlierSaveUndoesLaterEarnings()
    {
        var roster = new BrainRoster();
        var campaign = new object();
        var ana = new object();
        var sol = new object();
        (object, string, bool)[] members = [(ana, "Ana", false), (sol, "Sol", false)];
        var save = XElement.Parse(Crew);
        roster.Keep(ana, 50);
        roster.Campaign(campaign, save, members, false);
        roster.Keep(ana, 900);
        roster.Keep(sol, 70);
        roster.Campaign(campaign, save, members, true);
        Assert.Equal(50, roster.Money(ana));
        Assert.Null(roster.Money(sol));
    }

    [Fact]
    public void ADamagedBalanceChangesNoWallet()
    {
        var roster = new BrainRoster();
        var campaign = new object();
        var ana = new object();
        var sol = new object();
        (object, string, bool)[] members = [(ana, "Ana", false), (sol, "Sol", false)];
        var save = XElement.Parse(Crew);
        roster.Keep(ana, 50);
        roster.Keep(sol, 60);
        roster.Campaign(campaign, save, members, false);
        var rows = save.Descendants("Character").ToArray();
        rows[0].SetAttributeValue("flybrainmoney", 999);
        rows[1].SetAttributeValue("flybrainmoney", "lots");
        Assert.Throws<FormatException>(() => roster.Campaign(campaign, save, members, true));
        Assert.Equal(50, roster.Money(ana));
        Assert.Equal(60, roster.Money(sol));
    }

    [Fact]
    public void ADamagedAspirationChangesNoFly()
    {
        var roster = new BrainRoster();
        var campaign = new object();
        var ana = new object();
        var sol = new object();
        (object, string, bool)[] members = [(ana, "Ana", false), (sol, "Sol", false)];
        var save = XElement.Parse(Crew);
        roster.Keep(ana, 50);
        roster.Aspire(sol, Aspiration.Befriend("Ana"));
        roster.Campaign(campaign, save, members, false);
        save.SetAttributeValue("flybrainauto", true);
        save.Descendants("Character").First().SetAttributeValue("flybrainmoney", 999);
        save.Descendants("flybrainaspiration").Single().SetAttributeValue("reached", "lots");
        Assert.Throws<FormatException>(() => roster.Campaign(campaign, save, members, true));
        Assert.Equal(50, roster.Money(ana));
        Assert.Equal(Aspiration.Befriend("Ana"), roster.Aim(sol));
        Assert.False(roster.Bound(campaign));
    }

    [Theory]
    [InlineData("friend", 2, 8, true)]
    [InlineData("skill", 43, 50, true)]
    [InlineData("friend", 0, null, false)]
    [InlineData("friend", 8, 8, false)]
    [InlineData("friend", -2_000_000_000, 8, false)]
    [InlineData("friend", 2, 2_000_000_000, false)]
    [InlineData("fortune", 2, 8, false)]
    public void OnlyAnAspirationThatCanStillBeReachedComesBack(string kind, int reached, int? goal, bool kept)
    {
        var save = XElement.Parse("<session><bots><Character name='Ana'/></bots></session>");
        var aim = new XElement("flybrainaspiration", new XAttribute("kind", kind), new XAttribute("about", "Sol"), new XAttribute("reached", reached));
        aim.SetAttributeValue("goal", goal);
        save.Descendants("Character").Single().Add(aim);
        var roster = new BrainRoster();
        var ana = new object();
        roster.Campaign(new object(), save, [(ana, "Ana", false)], true);
        Assert.Equal(kept ? new Aspiration(kind, "Sol", reached, goal!.Value) : null, roster.Aim(ana));
    }

    [Fact]
    public void DamagedHopesComeBackAsOneWishAndSensibleNumbers()
    {
        var save = XElement.Parse("""
            <session><bots><Character name='Ana'>
                <flybrainhope item='guitar' seller='merchantoutpost' price='50' times='2147483647' wished='true'/>
                <flybrainhope item='guitar' seller='merchantcity' price='60' times='2'/>
                <flybrainhope item='turban' seller='merchantcity' price='-75' times='-3' wished='true'/>
            </Character></bots></session>
            """);
        var roster = new BrainRoster();
        var ana = new object();
        roster.Campaign(new object(), save, [(ana, "Ana", false)], true);
        var known = roster.Hopes(ana);
        Assert.Equal([("guitar", "merchantoutpost", 50, Hopes.Capacity, true), ("turban", "merchantcity", 0, 1, false)], known);
        known = Hopes.Note(known, "guitar", "merchantoutpost", 50, again: true);
        Assert.True(Thrift.Want(50, 0, Hopes.Find(known, "guitar")!.Value.Times, wishing: true) > 0f);
    }

    [Fact]
    public void AWishIsKeptWhenASaveHoldsTooManyHopes()
    {
        var save = XElement.Parse("<session><bots><Character name='Ana'/></bots></session>");
        save.Descendants("Character").Single().Add(Enumerable.Range(0, 9).Select(static i => new XElement("flybrainhope",
            new XAttribute("item", $"hat{i}"), new XAttribute("price", 75), new XAttribute("wished", i == 8))));
        var roster = new BrainRoster();
        var ana = new object();
        roster.Campaign(new object(), save, [(ana, "Ana", false)], true);
        Assert.Equal(Hopes.Capacity, roster.Hopes(ana).Length);
        Assert.Equal("hat8", Hopes.Wished(roster.Hopes(ana))?.Item);
    }

    [Fact]
    public void AReloadedPluginStillKnowsEveryFly()
    {
        var roster = new BrainRoster();
        var ana = new object();
        roster.Keep(ana, 340);
        roster.Remember(ana, [("guitar", "merchantoutpost", 50, 3, true)]);
        roster.Aspire(ana, Aspiration.Befriend("Sol"));
        var reloaded = new AssemblyLoadContext("reloaded", isCollectible: true);
        var type = reloaded.LoadFromAssemblyPath(typeof(BrainRoster).Assembly.Location).GetType(typeof(BrainRoster).FullName!)!;
        Assert.NotEqual(typeof(BrainRoster), type);
        object next = Activator.CreateInstance(type)!;
        object? Ask(string about) => type.GetMethod(about)!.Invoke(next, [ana]);
        Assert.Equal(340, Ask(nameof(BrainRoster.Money)));
        Assert.Equal(roster.Hopes(ana), Ask(nameof(BrainRoster.Hopes)));
        Assert.Equal(roster.Aim(ana).ToString(), Ask(nameof(BrainRoster.Aim))?.ToString());
    }
}
