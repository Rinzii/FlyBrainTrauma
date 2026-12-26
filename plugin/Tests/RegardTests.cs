using System.Linq;
using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class RegardTests
{
    [Fact]
    public void AnActIsJudgedAgainstWhatAFlyIsUsedTo()
    {
        var regard = new Regard();
        int praised = 0;
        int scolded = 0;
        for (int outing = 0; outing < 40; ++outing)
        {
            bool fun = outing % 2 == 0;
            for (int slice = 0; slice < 6; ++slice)
            {
                var (reward, punishment) = regard.Weigh(fun ? 1ul : 2ul, fun ? 0.08f : 0.01f, Regard.SliceSeconds);
                if (outing >= 10)
                {
                    praised += reward > 0 ? fun ? 1 : -1 : 0;
                    scolded += punishment > 0 ? fun ? -1 : 1 : 0;
                }
            }
        }

        Assert.True(praised >= 30, $"{praised} more lessons for the better act");
        Assert.True(scolded >= 30, $"{scolded} more lessons against the worse act");
    }

    [Fact]
    public void AFavoriteThatHasGoneStaleIsNotLearnedAsWorse()
    {
        var drives = new Drives(7);
        var familiar = new Familiarity(600f);
        var regard = new Regard();
        ulong update = 0;
        int favorite = 0;
        int spare = 0;
        for (int outing = 0; outing < 60; ++outing)
        {
            bool loved = outing % 5 != 0;
            ulong act = loved ? 1ul : 2ul;
            for (int i = 0; i < 400; ++i, update += 6)
            {
                drives.Pass(0.1f, working: false, accompanied: true);
            }

            for (int slice = 0; slice < 6; ++slice)
            {
                float before = drives.Unease;
                for (int i = 0; i < 40; ++i, update += 6)
                {
                    var savor = new Savor(Novelty: 1f - familiar.Of(act, update), Vivid: loved ? 1f : 0.7f);
                    before += drives.Staleness(savor, 0.1f);
                    drives.Enjoy(savor, 0.1f);
                    familiar.Expose(act, 0.1f / 90f, update);
                    drives.Pass(0.1f, working: false, accompanied: true);
                }

                var (reward, punishment) = regard.Weigh(act, before - drives.Unease, Regard.SliceSeconds);
                if (outing >= 20)
                {
                    favorite += loved ? (int)reward - (int)punishment : 0;
                    spare += loved ? 0 : (int)reward - (int)punishment;
                }
            }
        }

        Assert.True(favorite >= 0, $"the favorite netted {favorite}");
        Assert.True(spare < 0, $"the spare netted {spare}");
    }

    [Fact]
    public void SamenessTeachesNothing()
    {
        var regard = new Regard();
        var lessons = Enumerable.Range(0, 200).Select(_ => regard.Weigh(1, 0.05f, Regard.SliceSeconds)).ToArray().Skip(60);
        Assert.All(lessons, static lesson => Assert.Equal((0u, 0u), lesson));
    }

    [Fact]
    public void AShortBurstCountsForTheTimeItTook()
    {
        var regard = new Regard();
        for (int i = 0; i < 100; ++i)
        {
            regard.Weigh(1, 0.04f, Regard.SliceSeconds);
        }

        Assert.InRange(regard.Usual, 0.009f, 0.011f);
        Assert.Equal((0u, 0u), regard.Weigh(2, 0.005f, 0.5f));
        Assert.Equal((2u, 0u), regard.Weigh(3, 0.3f, 10f));
        Assert.Equal((0u, 2u), regard.Weigh(4, -0.4f, 1f));
        Assert.Equal((0u, 0u), regard.Weigh(5, 1f, 0f));
    }

    [Fact]
    public void OneActDoesNotCarryItsDebtToTheNext()
    {
        var regard = new Regard();
        Assert.Equal((0u, 0u), regard.Weigh(1, 0.018f, Regard.SliceSeconds));
        Assert.Equal((0u, 0u), regard.Weigh(2, 0.018f, Regard.SliceSeconds));
        Assert.Equal((2u, 0u), regard.Weigh(2, 0.018f, Regard.SliceSeconds));
    }
}
