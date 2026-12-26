using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class ServerProfileTests
{
    private readonly ServerProfile profile = new();
    private readonly long[] ticks = new long[(int)MeterField.Count];

    private void Frame(int second, DeviceReading device = default, RegionalCounts regions = default)
    {
        long start = Stopwatch.Frequency * second;
        ticks[(int)MeterField.Start] = start;
        ticks[(int)MeterField.WaitUs] = 500;
        ServerCost.RecordDevice(ticks, device);
        ServerCost.RecordRegions(ticks, regions);
        profile.Record(ticks, start + Stopwatch.Frequency / 100, 24, 12);
    }

    [Fact]
    public void RecordsOnlyWhileEnabledAndStartsFresh()
    {
        Frame(1);
        Assert.Equal(0, profile.Count);
        Assert.Equal("No profile samples to save", profile.Run("save"));
        profile.Run("on");
        Frame(2);
        profile.Run("on");
        Frame(3);
        Assert.Equal(2, profile.Count);
        Assert.Contains("mean queue wait 0.50 ms", profile.Run("status"));

        profile.Run("off");
        Frame(4);
        Assert.Equal(2, profile.Count);
        profile.Run("on");
        Assert.Equal(0, profile.Count);
        Frame(5);
        profile.Run("reset");
        Assert.True(profile.Enabled);
        Assert.Equal(0, profile.Count);
    }

    [Fact]
    [Trait("Data", "Graph")]
    public void ReportsTheActiveBackendOnlyWhenProfiling()
    {
        using var engine = BrainBatch.Load(Environment.GetEnvironmentVariable("FBT_GRAPH") ?? throw new InvalidOperationException("Set FBT_GRAPH to the converted graph."));
        using var brain = engine.StartBrain(11);
        engine.Submit(1);
        Assert.True(SpinWait.SpinUntil(() =>
        {
            engine.Poll();
            return brain.Latest.HasValue;
        }, TimeSpan.FromSeconds(5)));

        void Update()
        {
            ServerCost.BeginFrame();
            ServerCost.EndFrame(engine, 1, new RegionalCounts(1, 2, 3, 4, 5, 15));
            ServerCost.PostUpdate(1f / 60f);
        }

        ServerProfile live = ServerCost.Profile;
        live.Run("on");
        Update();
        string report = live.Run("off");
        Update();
        Assert.Equal(1, live.Count);
        DeviceReading device = engine.Device;
        Assert.Equal(BrainBatch.ChooseBackend(Environment.GetEnvironmentVariable("FBT_BACKEND")), device.Requested);
        Assert.Contains($"latest {DeviceReading.BackendName(device.Backend)}", report);
        uint[] platformGpus = OperatingSystem.IsMacOS() ? [DeviceReading.Metal] : [DeviceReading.Hip, DeviceReading.Cuda];
        if (device.Requested == DeviceReading.Cpu)
        {
            Assert.Equal(DeviceReading.Cpu, device.Backend);
            Assert.Equal(0u, device.Fallback);
        }
        else if (device.Backend == DeviceReading.Cpu)
        {
            Assert.NotEqual(0u, device.Fallback);
            Assert.Contains(device.Reason, report);
            Assert.DoesNotContain("MiB free", report);
        }
        else
        {
            Assert.Contains(device.Backend, platformGpus);
            Assert.True(device.Requested == DeviceReading.Auto || device.Requested == device.Backend);
        }
        Assert.Contains("batch 1, 0 queued", report);
        Assert.Contains("regional 1 active, 2 suspended, 3 archived, 4 loading, 5 failed, 15 total", report);
    }

    [Theory]
    [InlineData(2u, "HIP")]
    [InlineData(4u, "Metal 4")]
    [InlineData(5u, "CUDA")]
    public void ShowsCpuFallbackWithoutClaimingGpuUtilization(uint requested, string backend)
    {
        profile.Run("on");
        Frame(1, new DeviceReading { Requested = requested, Backend = 1, Fallback = 1, WorkerMs = 3.25f });
        string status = profile.Run("status");
        Assert.Contains($"latest CPU (requested {backend})", status);
        Assert.Contains($"{backend} not built for this platform", status);
        Assert.Contains("worker 3.25 ms", status);
        Assert.Equal(-1, ticks[(int)MeterField.BusyPpm]);
        Assert.DoesNotContain("% busy", status);
    }

    [Fact]
    public void MetalProfileUsesMeasuredTimeAndBufferSizes()
    {
        var device = new DeviceReading
        {
            Backend = 4, Requested = 3, Threads = 32, Dispatches = 7, Busy = 0.375f,
            AllocatedBytes = 24UL << 20, KernelMs = 4.75f, SyncMs = 0.125f
        };
        profile.Run("on");
        Frame(1, device);
        string status = profile.Run("status");
        Assert.Equal(375000, ticks[(int)MeterField.BusyPpm]);
        Assert.Equal(4750, ticks[(int)MeterField.KernelUs]);
        Assert.Equal(125, ticks[(int)MeterField.SyncUs]);
        Assert.Contains("latest Metal 4 (requested auto)", status);
        Assert.Contains("37.5% busy, GPU 4.75 ms, sync 0.12 ms, 24.0 MiB allocated", status);
        Assert.DoesNotContain("MiB free", status);
        Assert.DoesNotContain("upload", status);

        device.Busy = -1;
        device.KernelMs = 0;
        Frame(2, device);
        status = profile.Run("status");
        Assert.Equal(-1, ticks[(int)MeterField.BusyPpm]);
        Assert.Contains("GPU busy unavailable", status);
        Assert.DoesNotContain("GPU 0.00 ms", status);
    }

    [Fact]
    public void ExportsTheNewestWindowInOrderWithDeviceMeasurements()
    {
        var device = new DeviceReading
        {
            Requested = 3, Backend = 2, Threads = 128, Batch = 12, Queued = 3,
            AllocatedBytes = 5242880, TotalBytes = 8589934592, FreeBytes = 4294967296,
            KernelMs = 2.5f, UploadMs = 0.5f, DownloadMs = 0.25f, SyncMs = 0.125f,
            Busy = 0.375f, PrepareMs = 0.75f, FinishMs = 1.25f, WorkerMs = 5.5f
        };

        profile.Run("on");
        for (int i = 1; i <= ServerProfile.Capacity + 2; ++i)
        {
            device.Dispatches = (ulong)i;
            Frame(i, device, new RegionalCounts(1, 2, i, 4, 5, i + 12));
        }

        Assert.Equal(ServerProfile.Capacity, profile.Count);
        string status = profile.Run("status");
        Assert.Contains("HIP", status);
        Assert.Contains("37.5% busy", status);
        Assert.Contains("kernel 2.50 ms", status);
        Assert.Contains("5.0 MiB allocated", status);
        Assert.Contains("4096.0/8192.0 MiB free", status);
        Assert.Contains("regional 1 active, 2 suspended, 7202 archived, 4 loading, 5 failed, 7214 total", status);

        profile.Root = Directory.CreateTempSubdirectory("fbt-profile-").FullName;
        try
        {
            string queued = profile.Run("save");
            profile.Run("reset");
            Frame(1);
            profile.Finish();

            string path = Assert.Single(Directory.GetFiles(profile.Root, "*.csv"));
            Assert.Contains(path, queued);
            string[] rows = File.ReadAllLines(path);
            Assert.Equal(ServerProfile.Capacity + 1, rows.Length);
            string[] header = rows[0].Split(',');
            string[] first = rows[1].Split(',');
            Assert.Equal(header.Length, first.Length);
            Assert.Equal("2000000", first[0]);
            Assert.Equal("12", first[22]);
            Assert.Equal("gc_pause_us", header[22]);
            Assert.Equal("3,2,0,128,12,3,5242880,8589934592,4294967296,3,2500,500,250,125,375000,750,1250,5500", string.Join(',', first[23..41]));
            Assert.Equal("regional_active,regional_suspended,regional_archived,regional_loading,regional_failed,regional_total", string.Join(',', header[41..]));
            Assert.Equal("1,2,3,4,5,15", string.Join(',', first[41..]));
            Assert.EndsWith(",1,2,7202,4,5,7214", rows[^1]);
            Assert.Equal("7202", rows[^1].Split(',')[Array.IndexOf(header, "dispatches")]);
        }
        finally
        {
            Directory.Delete(profile.Root, recursive: true);
        }
    }
}
