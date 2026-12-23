using System;
using System.Runtime.InteropServices;
using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class DeviceReadingTests
{
    [Fact]
    public void PreservesTheNativeDeviceLayout()
    {
        Assert.Equal(216, Marshal.SizeOf<DeviceReading>());
        Assert.Equal(4, Marshal.OffsetOf<DeviceReading>(nameof(DeviceReading.Backend)).ToInt32());
        Assert.Equal(24, Marshal.OffsetOf<DeviceReading>(nameof(DeviceReading.AllocatedBytes)).ToInt32());
        Assert.Equal(56, Marshal.OffsetOf<DeviceReading>(nameof(DeviceReading.KernelMs)).ToInt32());
        Assert.Equal(84, Marshal.OffsetOf<DeviceReading>(nameof(DeviceReading.WorkerMs)).ToInt32());
    }

    [Theory]
    [InlineData(1u, "not built for this platform")]
    [InlineData(2u, "runtime unavailable")]
    [InlineData(3u, "no Metal 4 device")]
    [InlineData(4u, "kernel could not load")]
    [InlineData(5u, "insufficient device or staging memory")]
    [InlineData(6u, "outside packed Metal 4 limits")]
    [InlineData(7u, "execution failed")]
    [InlineData(8u, "exceeded the host budget")]
    [InlineData(99u, "unknown fallback 99")]
    public void ReportsMetalFallbackWithoutInventingDeviceMetrics(uint fallback, string reason)
    {
        var cpu = new DeviceReading { Backend = 1, Requested = 4, Fallback = fallback };
        Assert.Contains(reason, cpu.Reason);
        Assert.StartsWith("CPU (requested Metal 4", cpu.ToString());
        Assert.DoesNotContain("HIP", cpu.ToString());
        Assert.DoesNotContain("MiB", cpu.ToString());
        Assert.DoesNotContain("dispatches", cpu.ToString());
    }

    [Fact]
    public void AutoIsTheServerDefault()
    {
        Assert.Equal(DeviceReading.Auto, ComputeOptions.ServerBackend(null));
        Assert.Equal(DeviceReading.Auto, ComputeOptions.ServerBackend(""));
        Assert.Equal(DeviceReading.Cpu, ComputeOptions.ServerBackend("cpu"));
        Assert.Equal(DeviceReading.Hip, ComputeOptions.ServerBackend("HIP"));
        Assert.Equal(DeviceReading.Metal, ComputeOptions.ServerBackend(" Metal "));
        Assert.Equal(DeviceReading.Cpu, new ComputeOptions(DeviceReading.Cpu, 2, 0, 25).Requested);
    }

    [Fact]
    public void AutoFallbackNamesThePlatformBackend()
    {
        var cpu = new DeviceReading { Backend = 1, Requested = 3, Fallback = 3 };
        Assert.Equal(OperatingSystem.IsMacOS() ? "no Metal 4 device" : "no gfx1030 device", cpu.Reason);
        Assert.StartsWith("CPU (requested auto", cpu.ToString());
        cpu.Requested = 2;
        Assert.Equal("no gfx1030 device", cpu.Reason);
    }

    [Fact]
    public void MetalDoesNotPresentSystemMemoryAsFreeVram()
    {
        var device = new DeviceReading
        {
            Backend = 4, Requested = 4, Busy = -1, AllocatedBytes = 16UL << 20,
            FreeBytes = 8UL << 30, TotalBytes = 16UL << 30
        };
        string status = device.ToString();
        Assert.StartsWith("Metal 4 (requested Metal 4)", status);
        Assert.Contains("16.0 MiB allocated", status);
        Assert.DoesNotContain("MiB free", status);
        Assert.DoesNotContain("sync", status);
        Assert.Equal("", device.Reason);
    }
}
