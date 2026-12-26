using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class RegionalRosterTests
{
    [Fact]
    public void InvalidCrewRecordCannotChangeTheCampaignOrOtherActors()
    {
        var roster = new BrainRoster();
        var campaign = new object();
        var first = new object();
        var second = new object();
        (object, string, bool)[] members = [(first, "Ana", false), (second, "Sol", false)];
        var save = XElement.Parse("<session><bots><Character name='Ana'/><Character name='Sol'/></bots></session>");
        var identity = roster.Identify("server", campaign, first);
        roster.Campaign(campaign, save, members, false);
        var broken = new XElement(save);
        broken.SetAttributeValue("flybrainauto", true);
        broken.SetAttributeValue("flybrainfrozen", true);
        var bots = broken.Descendants("Character").ToArray();
        bots[0].SetAttributeValue("flybrainbound", true);
        bots[1].SetAttributeValue("flybrainexpected", "invalid");
        Assert.Throws<FormatException>(() => roster.Campaign(campaign, broken, members, true));
        Assert.True(roster.Blocked(campaign));
        Assert.False(roster.Bound(first));
        Assert.False(roster.Bound(campaign));
        Assert.True(roster.Learning(campaign));
        Assert.Throws<InvalidDataException>(() => roster.Identify("server", campaign, first));
        Assert.Throws<InvalidDataException>(() => new BrainRoster().Regional("server", campaign, "resident"));
        Assert.NotEqual(identity, roster.Identify("server", new object(), first));
        var preserved = new XElement(save);
        Assert.Throws<InvalidDataException>(() => roster.Campaign(campaign, save, members, false));
        Assert.True(XNode.DeepEquals(save, preserved));
        roster.Campaign(campaign, save, members, true);
        Assert.False(roster.Blocked(campaign));
        Assert.Equal(identity, roster.Identify("server", campaign, first));
    }

    [Fact]
    public void BrainsFollowTheSaveToAnotherServer()
    {
        const string key = "station-88/saved-resident-12";
        var roster = new BrainRoster();
        var campaign = new object();
        var actor = new object();
        var save = XElement.Parse("<session><bots><Character name='Ana'/></bots></session>");
        roster.Campaign(campaign, save, [(actor, "Ana", false)], false);
        Assert.Null(save.Attribute("flybrainserver"));

        var identity = roster.Identify("first port", campaign, actor);
        var resident = roster.Regional("first port", campaign, key);
        roster.Campaign(campaign, save, [(actor, "Ana", false)], false);

        var moved = new BrainRoster();
        var restored = new object();
        var returned = new object();
        moved.Campaign(restored, save, [(returned, "Ana", false)], true);
        Assert.Equal(identity, moved.Identify("second port", restored, returned));
        Assert.Equal(resident, moved.Regional("second port", restored, key));
        Assert.NotEqual(identity.Server, moved.Identify("second port", new object(), returned).Server);

        var again = new XElement(save);
        moved.Campaign(restored, again, [(returned, "Ana", false)], false);
        Assert.Equal((string?)save.Attribute("flybrainserver"), (string?)again.Attribute("flybrainserver"));

        save.SetAttributeValue("flybrainserver", "broken");
        Assert.Throws<InvalidDataException>(() => new BrainRoster().Campaign(new object(), save, [(new object(), "Ana", false)], true));
    }

    [Theory]
    [InlineData("<Character name='Ana'/>")]
    [InlineData("<Character name='Ana' originalname=''/>")]
    [InlineData("<Character name='Captain Ana' originalname='Ana'/>")]
    public void AFlyIsMatchedByTheNameItWasBornWith(string record)
    {
        var save = XElement.Parse($"<session><bots>{record}</bots></session>");
        var roster = new BrainRoster();
        var campaign = new object();
        roster.Campaign(campaign, save, [(new object(), "Ana", false)], true);
        Assert.False(roster.Blocked(campaign));
    }

    [Theory]
    [InlineData("flybrainid")]
    [InlineData("flybraincampaign")]
    public void MissingIdentityCannotBeSavedAndReloadedAsANewBrain(string missing)
    {
        var roster = new BrainRoster();
        var campaign = new object();
        var actor = new object();
        var save = XElement.Parse("<session><bots><Character name='Ana'/></bots></session>");
        roster.Campaign(campaign, save, [(actor, "Ana", false)], false);
        var owner = missing == "flybrainid" ? save.Element("bots")!.Element("Character")! : save;
        owner.SetAttributeValue(missing, null);
        Assert.Throws<InvalidDataException>(() => roster.Campaign(campaign, save, [(actor, "Ana", false)], true));

        var autosave = new XElement("session");
        Assert.Throws<InvalidDataException>(() => roster.Campaign(campaign, autosave, [], false));
        Assert.Throws<InvalidDataException>(() => new BrainRoster().Campaign(new object(), autosave, [], true));
    }
}
