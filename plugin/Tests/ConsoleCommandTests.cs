using System.Linq;
using System.Text;
using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class ConsoleCommandTests
{
    [Fact]
    public void RoutesOnlyTheHudToTheClient()
    {
        Assert.Equal(HudMode.Toggle, ClientCommand.Hud(["debug", "HUD"]));
        Assert.Equal(HudMode.Toggle, ClientCommand.Hud(["DEBUG", "hud"]));
        Assert.Equal(HudMode.Matrix, ClientCommand.Hud(["debug", "HUD", "MaTrIx"]));
        Assert.Equal(HudMode.Detailed, ClientCommand.Hud(["debug", "hud", "detailed"]));
        Assert.Equal(HudMode.Compact, ClientCommand.Hud(["debug", "hud", "compact"]));
        Assert.Equal(HudMode.Detailed, ClientCommand.Hud(["debug", "hud", "all"]));
        Assert.Equal(HudMode.Detailed, ClientCommand.Hud(["debug", "hud", "population"]));
        Assert.Equal(HudMode.Focus, ClientCommand.Hud(["debug", "hud", "focus"]));
        Assert.Equal(HudMode.Next, ClientCommand.Hud(["debug", "hud", "next"]));
        Assert.Equal(HudMode.Previous, ClientCommand.Hud(["debug", "hud", "prev"]));
        Assert.Null(ClientCommand.Hud(["bind", "auto"]));
        Assert.Equal("fbt bind auto off", ClientCommand.Relay(["bind", "auto", "off"]));
        Assert.Equal(HudMode.Off, ClientCommand.Hud(["debug", "hud", "off"]));
        Assert.Null(ClientCommand.Hud(["debug", "hud", "other"]));
        Assert.Null(ClientCommand.Hud(["debug", "hud", "matrix", "off"]));
        Assert.Null(ClientCommand.Hud(["watch", "hud"]));
        Assert.Null(ClientCommand.Hud([]));
        Assert.Equal("fbt", ClientCommand.Relay([]));
        Assert.Null(ClientCommand.Hud(["test", "scene", "disaster"]));
        Assert.Equal("fbt test scene disaster", ClientCommand.Relay(["test", "scene", "disaster"]));
        foreach (string command in new[] { "jobs", "jobtest", "undo", "offers", "brain", "senses", "body", "mood", "history" })
        {
            string[] args = ["debug", command];
            Assert.Null(ClientCommand.Hud(args));
            Assert.Equal($"fbt debug {command}", ClientCommand.Relay(args));
        }
    }

    [Fact]
    public void RelaysNamesAsSingleArguments()
    {
        Assert.Null(ClientCommand.Hud(["debug", "brain", "reset", "all"]));
        Assert.Equal("fbt debug brain reset all", ClientCommand.Relay(["debug", "brain", "reset", "all"]));
        Assert.Equal("fbt debug brain reset \"Ana Mo\"", ClientCommand.Relay(["debug", "brain", "reset", "Ana Mo"]));
        Assert.Equal("fbt watch \"葵 \\\"Mo\\\" \\\\ Pike\"", ClientCommand.Relay(["watch", "葵 \"Mo\" \\ Pike"]));
    }

    [Fact]
    public void SplitsConsoleReportsAtLineBreaksAndWordBoundaries()
    {
        string full = new('x', 200);
        string first = new string('x', 194) + " ";
        Assert.Equal(["jobs", full, first, "repair", "done"],
            ConsoleReply.Lines($"jobs\r\n{full}\n{first}repair\rdone\n").ToArray());
        Assert.Empty(ConsoleReply.Lines(""));
    }

    [Fact]
    public void KeepsUnicodeNamesIntactAndEachMessageWithinTheByteLimit()
    {
        string crew = string.Concat(Enumerable.Repeat("葵Á🛠", 500));
        string[] lines = ConsoleReply.Lines(crew).ToArray();
        var utf8 = new UTF8Encoding(false, true);
        Assert.All(lines, line => Assert.InRange(utf8.GetByteCount(line), 1, 200));
        Assert.Equal(crew, string.Concat(lines));
    }
}
