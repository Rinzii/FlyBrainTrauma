using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class CalibrationTests
{
    private const int Brains = 8;

    private static BenchmarkTiming Trial(uint gpuBrains, double mean, double p95)
        => new(Brains, new Placement(gpuBrains == 0 ? DeviceReading.Cpu : DeviceReading.Metal, 7, 512, 25, gpuBrains), mean, p95, 0, 12);

    private static uint Chosen(params BenchmarkTiming[] trials) => new Calibration("test", trials).Best(Brains).Plan.GpuLimit;

    [Fact]
    public void TheGpuTakesEveryBrainWhenItKeepsUp()
        => Assert.Equal(8u, Chosen(Trial(0, 2, 3), Trial(4, 3, 4), Trial(8, 6, 9)));

    [Fact]
    public void AGpuThatFallsBehindSharesTheWork()
        => Assert.Equal(4u, Chosen(Trial(0, 6, 9), Trial(4, 7, 10), Trial(8, 14, 20)));

    [Fact]
    public void TheFastestPlanWinsWhenNothingKeepsUp()
        => Assert.Equal(0u, Chosen(Trial(0, 20, 24), Trial(4, 25, 30), Trial(8, 40, 50)));
}
