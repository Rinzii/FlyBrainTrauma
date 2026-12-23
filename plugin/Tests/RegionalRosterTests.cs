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
