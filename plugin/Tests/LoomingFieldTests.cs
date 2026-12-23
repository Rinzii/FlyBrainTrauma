using System;
using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class LoomingFieldTests
{
    private const float Tick = 1f / 60f;

    private readonly LoomingField field = new();

    private Stimulus? Run(int ticks, Func<int, Sighting[]> scene)
    {
        Stimulus? seen = null;
        for (int tick = 0; tick < ticks; tick++)
        {
            seen = field.Update(scene(tick), Tick);
        }

        return seen;
    }

    private static Sighting At(float x, bool visible = true, ulong id = 7) => new(id, x, 0f, 0.5f, visible);

    [Fact]
    public void SeesNothingInAnEmptyScene() => Assert.Null(Run(1, static _ => []));

    [Fact]
    public void MeasuresAnApproachFromTheRight()
    {
        Stimulus seen = Run(60, static tick => [At(6f - 3f * tick * Tick)])!.Value;

        Assert.Equal(7ul, seen.Id);
        Assert.InRange(seen.ClosingMps, 2.8f, 3.01f);
        Assert.InRange(seen.DistanceM, 3.04f, 3.06f);
        Assert.Equal(2 * Math.Atan(0.5 / seen.DistanceM) * 180 / Math.PI, seen.SizeDeg, 3);
        double expected = 2 * 0.5 * seen.ClosingMps / (seen.DistanceM * seen.DistanceM + 0.25) * 180 / Math.PI;
        Assert.Equal(expected, seen.ExpansionDegPerS, 2);
        Assert.Equal(90f, seen.BearingDeg);
    }

    [Fact]
    public void PutsTheLeftSideAtANegativeBearing()
        => Assert.Equal(-90f, Run(10, static _ => [At(-3f)])!.Value.BearingDeg);

    [Theory]
    [InlineData(0.002f)]
    [InlineData(0.01f)]
    public void StandingStillWithNoisyPositionsDoesNotLoom(float noise)
    {
        var random = new Random(4);
        for (int tick = 0; tick < 600; tick++)
        {
            float wobble = noise * (random.NextSingle() * 2f - 1f);
            Assert.Equal(0f, field.Update([At(3f + wobble)], Tick)!.Value.ExpansionDegPerS);
        }
    }

    [Fact]
    public void WalkingPastAStationaryCrewmateDoesNotTriggerEscape()
    {
        for (int tick = 0; tick < 90; ++tick)
        {
            var seen = field.Update([At(2f - 3f * Tick * tick)], Tick, 3f * Tick);
            Assert.Equal(0f, seen!.Value.ExpansionDegPerS);
        }
    }

    [Fact]
    public void StillSeesAPersonRunningAtTheMovingBot()
    {
        Stimulus? seen = null;
        for (int tick = 0; tick < 60; ++tick)
        {
            seen = field.Update([At(6f - 4f * Tick * tick)], Tick, Tick);
        }

        Assert.InRange(seen!.Value.ClosingMps, 2.9f, 3.01f);
    }

    [Fact]
    public void GoingAwayDoesNotLoom()
        => Assert.Equal(0f, Run(60, static tick => [At(2f + 3f * tick * Tick)])!.Value.ExpansionDegPerS);

    [Fact]
    public void ContrastFallsWithDistanceAndTracksEndAtAWall()
    {
        Assert.Equal(MathF.Exp(-1.5f), Run(1, static _ => [At(3f)])!.Value.Contrast, 4);
        Assert.Null(Run(1, static _ => [At(3f, visible: false)]));
        Assert.Equal(0f, Run(1, static _ => [At(1f)])!.Value.ClosingMps);
        Assert.Equal(8ul, Run(1, static _ => [At(0.5f, visible: false), At(5f, id: 8)])!.Value.Id);
    }

    [Fact]
    public void AttendsToTheOneThatApproachesRatherThanTheNearest()
    {
        Stimulus seen = Run(30, static tick => [At(1f, id: 1), At(-6f + 3f * tick * Tick, id: 2)])!.Value;

        Assert.Equal(2ul, seen.Id);
    }

    [Fact]
    public void SomeoneWhoReappearsElsewhereDoesNotLoomAtOnce()
    {
        Run(5, static _ => [At(9f)]);
        Run(1, static _ => []);

        Assert.Equal(0f, field.Update([At(2f)], Tick)!.Value.ExpansionDegPerS);
    }
}
