using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class WalkTests
{
    private readonly Walk walk = new();

    private static Command Decided(float thrust, float turn, uint flags = 0) => new() { Thrust = thrust, Turn = turn, Flags = flags, UpdateIndex = 100 };

    [Theory]
    [InlineData(1f, -0.9f, -1f)]
    [InlineData(0.5f, 0.4f, 0.5f)]
    [InlineData(0f, 0.9f, 0f)]
    [InlineData(1f, 0.02f, 0f)]
    public void TurnPicksTheSideAndThrustTheSpeed(float thrust, float turn, float expected)
        => Assert.Equal(expected, walk.Step(Decided(thrust, turn), 102));

    [Fact]
    public void KeepsRunningWhileTheTurnSignalHoversAroundTheThreshold()
    {
        Assert.Equal(-1f, walk.Step(Decided(1f, -0.06f), 102));
        Assert.Equal(-1f, walk.Step(Decided(1f, -0.04f), 102));
        Assert.Equal(-1f, walk.Step(Decided(1f, 0.03f), 102));
    }

    [Fact]
    public void AClearOppositeTurnChangesSides()
    {
        walk.Step(Decided(1f, -0.06f), 102);
        Assert.Equal(1f, walk.Step(Decided(1f, 0.06f), 102));
    }

    [Fact]
    public void ForgetsTheSideOnceCalm()
    {
        walk.Step(Decided(1f, -0.06f), 102);
        walk.Step(Decided(0f, 0f), 102);
        Assert.Equal(0f, walk.Step(Decided(1f, -0.04f), 102));
    }

    [Fact]
    public void AMutedBrainDoesNotWalk() => Assert.Equal(0f, walk.Step(Decided(1f, 1f, Walk.MutedFlag), 102));

    [Fact]
    public void AnOldCommandDoesNotWalk()
    {
        Assert.Equal(1f, walk.Step(Decided(1f, 1f), 100 + Walk.MaxAgeUpdates));
        Assert.Equal(0f, walk.Step(Decided(1f, 1f), 101 + Walk.MaxAgeUpdates));
    }
}
