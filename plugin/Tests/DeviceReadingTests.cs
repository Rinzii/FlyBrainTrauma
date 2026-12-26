using System;
using System.Linq;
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
    [InlineData(0b00010u, new[] { 0, 1 })]
    [InlineData(0b10010u, new[] { 0, 1, 3, 4 })]
    [InlineData(0b00110u, new[] { 0, 1, 2, 3 })]
    [InlineData(0b100010u, new[] { 0, 1, 3, 5 })]
    public void OffersOnlyBackendsTheMachineHas(uint supported, int[] offered)
        => Assert.Equal(offered, Enumerable.Range(0, 6).Where(backend => Backends.Offers(supported, backend)));

    [Fact]
    public void TheEngineCanOpenEveryBackendItLists()
    {
        string graph = Environment.GetEnvironmentVariable("FBT_GRAPH") ?? throw new InvalidOperationException("Set FBT_GRAPH to the converted graph.");
        uint[] known = [DeviceReading.Cpu, DeviceReading.Hip, DeviceReading.Metal, DeviceReading.Cuda];
        uint[] listed = known.Where(backend => Backends.Offers(Backends.Supported, (int)backend)).ToArray();
        Assert.Contains(DeviceReading.Cpu, listed);
        Assert.All(listed, backend =>
        {
            using var batch = BrainBatch.Load(graph, new ComputeOptions(backend, 0, 0));
            Assert.Equal(backend, batch.Device.Backend);
            Assert.Equal(0u, batch.Device.Fallback);
        });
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

    [Theory]
    [InlineData(2u, "HIP runtime unavailable", "no gfx1030 device")]
    [InlineData(5u, "CUDA runtime unavailable", "no supported NVIDIA device")]
    public void NamesTheBackendThatWasAskedFor(uint requested, string runtime, string target)
    {
        Assert.Equal(runtime, new DeviceReading { Backend = 1, Requested = requested, Fallback = 2 }.Reason);
        Assert.Equal(target, new DeviceReading { Backend = 1, Requested = requested, Fallback = 3 }.Reason);
    }

    [Fact]
    public void AutoIsTheServerDefault()
    {
        Assert.Equal(DeviceReading.Auto, ComputeOptions.ServerBackend(null));
        Assert.Equal(DeviceReading.Auto, ComputeOptions.ServerBackend(""));
        Assert.Equal(DeviceReading.Cpu, ComputeOptions.ServerBackend("cpu"));
        Assert.Equal(DeviceReading.Hip, ComputeOptions.ServerBackend("HIP"));
        Assert.Equal(DeviceReading.Metal, ComputeOptions.ServerBackend(" Metal "));
        Assert.Equal(DeviceReading.Cuda, ComputeOptions.ServerBackend("cuda"));
        Assert.Equal(DeviceReading.Cpu, new ComputeOptions(DeviceReading.Cpu, 2, 0, 25).Requested);
    }

    [Fact]
    public void AutoFallbackNamesThePlatformBackend()
    {
        var cpu = new DeviceReading { Backend = 1, Requested = 3, Fallback = 3 };
        Assert.Equal(OperatingSystem.IsMacOS() ? "no Metal 4 device" : "no supported GPU", cpu.Reason);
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
