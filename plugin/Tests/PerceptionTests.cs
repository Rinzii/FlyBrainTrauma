using System.Collections.Generic;
using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class PerceptionTests
{
    [Fact]
    public void IndexHandlesNegativeCoordinatesBoundariesMovementAndRoundChange()
    {
        var bins = new SpatialBins<string>();
        var local = new List<string>();
        bins.Add("engineer", -1000, 0);
        bins.Add("medic", 0, -999);
        bins.Add("guard", 3001, 0);
        bins.Add("second medic", 0, -999);
        bins.Near(0, 0, local);
        Assert.Equal(new[] { "engineer", "second medic", "medic" }, local);
        bins.Near(3999, 0, local);
        Assert.Equal(new[] { "guard" }, local);
        bins.Clear();
        bins.Near(3999, 0, local);
        Assert.Empty(local);
    }

    [Fact]
    public void WaterOpacityAndRangeRestrictSight()
    {
        Assert.True(Perception.WithinSight(1000 * 1000, false, 0f));
        Assert.False(Perception.WithinSight(1001 * 1001, false, 0f));
        Assert.False(Perception.WithinSight(401 * 401, true, 0f));
        Assert.True(Perception.WithinSight(399 * 399, true, 0f));
        Assert.False(Perception.WithinSight(501 * 501, false, 0.5f));
        Assert.False(Perception.WithinSight(0, false, 1));
    }

    [Fact]
    public void ShutDoorLongPathUnderwaterAndMaskingPreventClearSpeech()
    {
        Assert.True(Perception.Local(0.15f, 0.2f, true, 0, 0, false) > 0);
        Assert.Equal(0, Perception.Local(0.01f, 0.02f, false, 0, 0, false));
        Assert.Equal(0, Perception.Local(0.1f, 0.4f, true, 0, 0, false));
        Assert.Equal(0, Perception.Local(0.3f, 0.1f, true, 0, 0, false));
        Assert.Equal(0, Perception.Local(0.15f, 0.2f, true, 0, 0, true));
        Assert.Equal(0, Perception.Local(0.15f, 0.2f, true, 0.05f, 0.1f, false));
    }

    [Fact]
    public void ClearEarsHearAndMuffledEarsStruggle()
    {
        Assert.Equal(0f, Perception.Muffling(1f));
        Assert.True(Perception.Radio(true, true, 0.1f, Perception.Muffling(1f), 0f) > 0f);
        Assert.True(Perception.Radio(true, true, 0.03f, Perception.Muffling(0.2f), 0f) > 0f);
        Assert.Equal(0f, Perception.Radio(true, true, 0.1f, Perception.Muffling(0.2f), 0f));
        Assert.Equal(0f, Perception.Radio(true, true, 0f, Perception.Muffling(0f), 0f));
    }

    [Fact]
    public void RadioRequiresBothEndsAndAnIntelligibleTransmission()
    {
        Assert.True(Perception.Radio(true, true, 0.1f, 0, 0) > 0);
        Assert.Equal(0, Perception.Radio(false, true, 0.1f, 0, 0));
        Assert.Equal(0, Perception.Radio(true, false, 0.1f, 0, 0));
        Assert.Equal(0, Perception.Radio(true, true, 0.4f, 0, 0));
        Assert.Equal(0, Perception.Radio(true, true, 0.05f, 0.25f, 0));
    }
}
