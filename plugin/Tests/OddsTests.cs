using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class OddsTests
{
    private const float Mudraptor = 240f;
    private const float Gun = 80f;

    [Fact]
    public void AWeaponMattersMoreThanTraining()
    {
        float unarmedGuard = Odds.Might(1f, 0f, fighter: true);
        float armedCook = Odds.Might(1f, Gun, fighter: false);
        Assert.True(armedCook > 3f * unarmedGuard);
        Assert.True(Odds.Might(1f, Gun, fighter: true) > armedCook);
        Assert.Equal(0f, Odds.Might(-0.4f, Gun, fighter: true));
    }

    [Fact]
    public void ACrewStandsABetterChanceThanAnyOneOfThem()
    {
        float one = Odds.Might(1f, Gun, fighter: false);
        float alone = Odds.Share(one, Mudraptor);
        float together = Odds.Share(4f * one, Mudraptor);
        Assert.True(alone < Odds.Even);
        Assert.True(together > Odds.Even);
        Assert.Equal(1f, Odds.Share(0f, 0f));
        Assert.Equal(0f, Odds.Share(0f, Mudraptor));
    }

    [Fact]
    public void ALoneUnarmedFlyRunsAndAnArmedGroupFights()
    {
        float lost = Odds.Share(Odds.Might(1f, 0f, fighter: false), 6f * Mudraptor);
        float backed = Odds.Share(6f * Odds.Might(1f, Gun, fighter: false), 6f * Mudraptor);
        Assert.True(Drives.Dread(1f, fighter: false, lost) > Odds.Resolve(lost, armed: false, fighter: false));
        Assert.True(Drives.Dread(1f, fighter: false, backed) < Odds.Resolve(backed, armed: true, fighter: false));
        Assert.True(Drives.Dread(0.2f, fighter: true, 1f) > Odds.Resolve(1f, armed: true, fighter: true));
    }

    [Theory]
    [InlineData(0.6f, false, 0f, true)]
    [InlineData(0.3f, false, 5f, false)]
    [InlineData(0.3f, true, 5f, false)]
    [InlineData(0.3f, true, Odds.PatienceSeconds, true)]
    [InlineData(0.3f, false, Odds.PatienceSeconds, false)]
    [InlineData(0.1f, true, Odds.PatienceSeconds, false)]
    public void TheCrewHoldsTogetherUntilItHasAChance(float odds, bool everyone, float waited, bool strikes) =>
        Assert.Equal(strikes, Odds.Strike(odds, everyone, waited));
}
