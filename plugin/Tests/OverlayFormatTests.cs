using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class OverlayFormatTests
{
    [Fact]
    public void OnlyAnotherFormatStopsTheOverlay()
    {
        Assert.Null(OverlayFormat.Mismatch(OverlayFormat.Number, "0.0.1.0"));
        Assert.Equal($"Server runs FlyBrainTrauma 7.0.0.0, you have {OverlayFormat.Version}. The HUD needs the same version on both.",
            OverlayFormat.Mismatch(OverlayFormat.Number + 1, "7.0.0.0"));
    }
}
