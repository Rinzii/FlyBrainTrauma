using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class FamiliarityTests
{
    [Fact]
    public void ThingsBecomeFamiliarAndFeelNewAgainWithTime()
    {
        var familiar = new Familiarity(600f);
        Assert.Equal(0f, familiar.Of(7, 0));
        familiar.Expose(7, 0.6f, 0);
        familiar.Expose(7, 0.6f, 0);
        Assert.Equal(1f, familiar.Of(7, 0));
        Assert.Equal(0f, familiar.Of(8, 0));
        Assert.InRange(familiar.Of(7, 600 * 60), 0.3f, 0.45f);
        Assert.Equal(0f, familiar.Of(7, 6_000 * 60));
    }

    [Fact]
    public void ManyShortMomentsAddUpToRoutine()
    {
        const ulong updates = 90 * 60;
        var familiar = new Familiarity(600f);
        for (ulong update = 1; update <= updates; ++update)
        {
            familiar.Expose(7, 1f / updates, update);
        }

        Assert.InRange(familiar.Of(7, updates), 0.9f, 0.95f);
        Assert.Equal(0f, familiar.Of(7, 6_000 * 60));
    }

    [Fact]
    public void OnlyTheFaintestMemoryIsDroppedWhenFull()
    {
        var familiar = new Familiarity(600f);
        familiar.Expose(1, 0.05f, 0);
        for (ulong key = 2; key <= 200; ++key)
        {
            familiar.Expose(key, 0.9f, 0);
        }

        Assert.Equal(128, familiar.Count);
        Assert.Equal(0f, familiar.Of(1, 0));
        Assert.True(familiar.Of(200, 0) > 0f);
    }
}
