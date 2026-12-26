using System.Linq;
using System.Xml.Linq;
using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class DreamTests
{
    [Fact]
    public void AFlyDreamsOfItsStrongestExperienceFirstAndOnlyOnce()
    {
        var diary = new Diary();
        diary.Note(5, 1, 0, "guitar");
        diary.Note(9, 0, 3, "a fire");
        diary.Note(12, 2, 0, "Ana");
        Assert.Null(diary.Sleep(5f));
        Assert.Equal((9u, -3, "a fire"), diary.Sleep(6f));
        Assert.Null(diary.Sleep(1f));
        Assert.Equal((12u, 2, "Ana"), diary.Sleep(10f));
        Assert.Equal((5u, 1, "guitar"), diary.Sleep(10f));
        Assert.Null(diary.Sleep(100f));
    }

    [Fact]
    public void NothingFeltMeansNoDream()
    {
        var diary = new Diary();
        diary.Note(0, 3, 0, "nothing");
        diary.Note(4, 0, 0, "a dull pump");
        diary.Note(4, 2, 2, "a mixed blessing");
        diary.Note(4, 2, 0, "");
        Assert.Equal(0, diary.Count);
        Assert.Null(diary.Sleep(60f));
    }

    [Fact]
    public void AFullDayForgetsTheFaintestAndKeepsOneEntryForEachThing()
    {
        var diary = new Diary();
        diary.Note(1, 1, 0, "faint");
        foreach (uint cue in Enumerable.Range(2, 8).Select(static cue => (uint)cue))
        {
            diary.Note(cue, 2, 0, $"thing {cue}");
        }

        diary.Note(3, 0, 1, "thing 3 again");
        Assert.Equal(8, diary.Count);
        var dreams = Enumerable.Range(0, 8).Select(_ => diary.Sleep(10f)!.Value).ToArray();
        Assert.DoesNotContain(dreams, static dream => dream.About is "faint" or "thing 3 again");
        Assert.Equal(8, dreams.Select(static dream => dream.Cue).Distinct().Count());
    }

    [Fact]
    public void BrokenSleepBringsNoDream()
    {
        var diary = new Diary();
        diary.Note(5, 1, 0, "guitar");
        Assert.Null(diary.Sleep(9f));
        diary.Wake();
        Assert.Null(diary.Sleep(9f));
        Assert.NotNull(diary.Sleep(1f));
    }

    [Theory]
    [InlineData(0f, 10)]
    [InlineData(43.6f, 50)]
    [InlineData(50f, 60)]
    [InlineData(97f, 100)]
    public void MasteryIsAlwaysTheNextStepUp(float level, int goal)
    {
        var aim = Aspiration.Master("helm", level);
        Assert.Equal(goal, aim!.Value.Goal);
        Assert.True(aim.Value.Reachable);
        Assert.True((aim.Value with { Reached = goal }) is { Met: true, Reachable: false });
    }

    [Fact]
    public void AMasterHasNothingLeftToReachAndFearQuietsAmbition()
    {
        Assert.Null(Aspiration.Master("helm", 100f));
        Assert.True(Aspiration.Pull(0f) is > 1.1f and < 1.15f);
        Assert.Equal(1f, Aspiration.Pull(1f));
        Assert.Equal(1f, Aspiration.Pull(5f));
    }

    [Fact]
    public void AnAspirationSurvivesASaveAndAReachedOneIsGone()
    {
        var roster = new BrainRoster();
        var ana = new object();
        var save = XElement.Parse("<session><bots><Character name='Ana'/></bots></session>");
        var aim = Aspiration.Befriend("Sol") with { Reached = 3 };
        roster.Aspire(ana, aim);
        roster.Campaign(new object(), save, [(ana, "Ana", false)], false);
        roster.Campaign(new object(), save, [(ana, "Ana", false)], false);

        var returned = new object();
        var loaded = new BrainRoster();
        loaded.Campaign(new object(), save, [(returned, "Ana", false)], true);
        Assert.Equal(aim, loaded.Aim(returned));

        roster.Aspire(ana, null);
        roster.Campaign(new object(), save, [(ana, "Ana", false)], false);
        loaded.Campaign(new object(), save, [(returned, "Ana", false)], true);
        Assert.Null(loaded.Aim(returned));
    }
}
