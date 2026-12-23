using System;
using System.IO;
using System.Text.Json;
using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class RegionalSettingsTests
{
    [Fact]
    public void RegionalControlIsOptInAndFiltersCategories()
    {
        Assert.False(RegionalSettings.Parse("{}").Enabled);
        var config = RegionalSettings.Parse("""{"Enabled":true,"Categories":["outpost","traveler"],"AdmissionsPerTick":1}""");
        Assert.True(config.Enabled);
        Assert.True(config.Includes("outpost"));
        Assert.True(config.Includes("traveler"));
        Assert.False(config.Includes("submarine"));
        Assert.False(config.Includes("other"));
        Assert.Equal(1, config.AdmissionsPerTick);
        Assert.Throws<JsonException>(() => RegionalSettings.Parse("""{"Category":"outpost"}"""));
    }

    [Theory]
    [InlineData("""{"AdmissionsPerTick":3}""")]
    [InlineData("""{"MaxPending":0}""")]
    [InlineData("""{"RadiusMeters":0}""")]
    [InlineData("""{"PrefetchMeters":-1}""")]
    [InlineData("""{"HysteresisMeters":-1}""")]
    [InlineData("""{"GraceSeconds":-1}""")]
    [InlineData("""{"SuspendSeconds":-1}""")]
    [InlineData("""{"HostMiB":-1}""")]
    [InlineData("""{"GpuMiB":-1}""")]
    [InlineData("""{"MaxActive":513}""")]
    [InlineData("""{"MaxSuspended":513}""")]
    [InlineData("""{"Categories":["invalid"]}""")]
    public void InvalidSettingsFailClosed(string input) => Assert.Throws<InvalidDataException>(() => RegionalSettings.Parse(input));

    [Fact]
    public void CrewAndMemoryBudgetsConstrainPopulation()
    {
        var settings = new RegionalSettings { HostMiB = 96, MaxActive = 8, MaxSuspended = 2, GpuMiB = 128 };
        Assert.Equal(3, settings.Capacity(1, default));
        Assert.Equal(1, settings.Capacity(BrainBatch.MaxBrains - 1, default));
        Assert.Equal(0, settings.Capacity(BrainBatch.MaxBrains, default));
        Assert.Equal(2, settings.SuspensionCapacity(0));
        Assert.Equal(1, settings.SuspensionCapacity(2));
        Assert.Equal(0, settings.SuspensionCapacity(3));
        Assert.True(settings.CanStage(1, 1));
        Assert.False(settings.CanStage(1, 2));

        var device = new DeviceReading { Backend = 2, Batch = 2, AllocatedBytes = 112UL << 20 };
        Assert.Equal(2, settings.Capacity(1, device));
        device.TotalBytes = 1024UL << 20;
        device.FreeBytes = 1UL << 20;
        Assert.Equal(1, settings.Capacity(1, device));
        device.AllocatedBytes = 129UL << 20;
        Assert.Equal(0, settings.Capacity(1, device));
    }

    [Fact]
    public void MetalRespectsGpuBudgetsWithoutADedicatedMemoryReading()
    {
        var settings = new RegionalSettings { GpuMiB = 128 };
        var device = new DeviceReading { Backend = 4, Batch = 2, AllocatedBytes = 112UL << 20 };
        Assert.Equal(2, settings.Capacity(1, device));
        Assert.Equal(0, (settings with { GpuMiB = 0 }).Capacity(1, device));
        device.Backend = 1;
        device.Requested = 4;
        device.Fallback = 2;
        Assert.Equal(settings.MaxActive, (settings with { GpuMiB = 0 }).Capacity(1, device));
    }

    [Fact]
    public void OnlyBoundBrainsHaveExitHysteresisAndGrace()
    {
        var config = new RegionalSettings();
        RegionalWindow window = new();
        window.Update(config, 0, 81, false, false);
        Assert.False(window.Warm);
        window.Update(config, 1, 80, false, false);
        Assert.True(window.Warm);
        window.Update(config, 2, 51, false, false);
        Assert.False(window.Active);
        window.Update(config, 3, 50, false, false);
        Assert.True(window.Active);
        window.Update(config, 4, 51, false, false);
        Assert.False(window.Active);
        window.Update(config, 5, 60, false, true);
        Assert.True(window.Active);
        window.Update(config, 14.99, 200, false, true);
        Assert.True(window.Active);
        window.Update(config, 15, 200, false, true);
        Assert.False(window.Active);
        window.Update(config, 44.99, 200, false, false);
        Assert.True(window.Warm);
        window.Update(config, 45, 200, false, false);
        Assert.False(window.Warm);
    }

    [Fact]
    public void DockingAndTravelOverrideDistanceIndependentlyForEveryVisit()
    {
        var config = new RegionalSettings { GraceSeconds = 0, SuspendSeconds = 0 };
        var windows = new RegionalWindow[1000];
        for (int tick = 0; tick < 200; ++tick)
        {
            bool docked = tick % 2 == 0;
            int traveler = tick / 2;
            for (int i = 0; i < windows.Length; ++i)
            {
                ref var window = ref windows[i];
                bool relevant = docked || i == traveler;
                window.Update(config, tick, float.PositiveInfinity, relevant, window.Active);
                Assert.Equal(relevant, window.Active);
                Assert.Equal(relevant, window.Warm);
            }
        }
    }
}
