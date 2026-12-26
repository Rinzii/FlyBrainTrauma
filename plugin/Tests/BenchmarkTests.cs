using System;
using System.Linq;
using System.Threading;
using Xunit;
using Xunit.Abstractions;

namespace FlyBrainTrauma.Tests;

[Trait("Data", "Graph")]
public sealed class BenchmarkTests(ITestOutputHelper log)
{
    private static string Graph => Environment.GetEnvironmentVariable("FBT_GRAPH")!;

    private void Drain(LiveCalibration calibration, int count)
    {
        var start = System.Diagnostics.Stopwatch.StartNew();
        while (calibration.Busy)
        {
            if (calibration.Tick(count) is { } message) log.WriteLine(message);

            Assert.True(start.Elapsed.TotalSeconds < 35, calibration.Status);
            Thread.Sleep(5);
        }
    }

    [Fact]
    public void AutoApplyPersistsAndCancelKeepsTheRunningPlacement()
    {
        var root = System.IO.Directory.CreateTempSubdirectory("fbt-calibration-").FullName;
        var settings = new ComputeOptions(DeviceReading.Auto, 0, 0, 25);
        Placement chosen;
        using (var batch = BrainBatch.Load(Graph, settings))
        using (var calibration = new LiveCalibration(batch, Graph, root, settings))
        {
            var fly = batch.StartBrain(79);
            fly.Observe(null, new CrewStimulus(.8f, .3f, false));
            batch.Submit(1);
            batch.FinishTrial(default);
            using var before = fly.Snapshot(false);
            var original = before.Capture();
            Assert.Contains("Calibrating", calibration.Command("", 5, 1));
            Drain(calibration, 5);
            Assert.Contains("Applied", calibration.Status);
            chosen = Placement.Current(batch);

            calibration.Command("", 5, 1);
            calibration.Command("cancel", 5);
            Drain(calibration, 5);
            Assert.Contains("canceled", calibration.Status);
            Assert.Equal(chosen, Placement.Current(batch));
            Assert.Equal(32ul, batch.Statistics().StepsCompleted);
            using var after = fly.Snapshot(false);
            Assert.True(original.AsSpan().SequenceEqual(after.Capture()));
        }

        foreach (string setting in new[] { "FBT_METAL_THREADS", "FBT_HIP_THREADS", "FBT_CUDA_THREADS" })
        {
            string? threads = Environment.GetEnvironmentVariable(setting);
            try
            {
                Environment.SetEnvironmentVariable(setting, "128");
                using var changed = BrainBatch.Load(Graph, settings);
                using var stale = new LiveCalibration(changed, Graph, root, settings);
                Assert.Contains("settings changed", stale.Status);
            }
            finally
            {
                Environment.SetEnvironmentVariable(setting, threads);
            }
        }

        using var restored = BrainBatch.Load(Graph, settings);
        using var loaded = new LiveCalibration(restored, Graph, root, settings);
        Drain(loaded, 5);
        Assert.Contains("Applied", loaded.Status);
        Assert.Equal(chosen, Placement.Current(restored));

        loaded.Command("reset", 5);
        Drain(loaded, 5);
        Assert.Contains("cleared", loaded.Status);
        Assert.Contains("first", loaded.Command("apply", 5));
        using var cleared = new LiveCalibration(restored, Graph, root, settings);
        Assert.Equal("No benchmark saved.", cleared.Status);
    }

    [Fact]
    public void FailedSaveRestoresTheOriginalPlacement()
    {
        using var batch = BrainBatch.Load(Graph, new ComputeOptions(DeviceReading.Cpu, 1, 0, 25));
        var prior = Placement.Current(batch);
        using var calibration = new LiveCalibration(batch, Graph, Graph, new ComputeOptions(DeviceReading.Cpu, 1, 0, 25));
        calibration.Command("", 5, 1);
        Drain(calibration, 5);
        Assert.Contains("Previous settings restored", calibration.Status);
        Assert.Equal(prior, Placement.Current(batch));
    }

    [Fact]
    public void DisposableTrialsMatchCpuAndMeasureTheActualSplit()
    {
        var profile = ServerBenchmark.Run(Graph, "test", new Placement(DeviceReading.Cpu, 2, 0, 25, 0), 5, 1, log.WriteLine, default);
        Assert.Contains(profile.Trials, t => t.Plan.Backend == DeviceReading.Cpu);
        Assert.All(profile.Trials, t => Assert.True(t.MeanMs > 0 && double.IsFinite(t.Score)));
        if (profile.Trials.Any(t => t.Plan.GpuLimit > 0))
            Assert.Contains(profile.Trials, t => t.Plan.GpuLimit > 0 && t.Plan.GpuLimit < t.Population && t.OverlapMs > 0);
        log.WriteLine(profile.Report(profile.Best(5)));
    }

    [Fact]
    public void MigrationPreservesIndependentBrainActivityAndLearning()
    {
        using var live = BrainBatch.Load(Graph, new ComputeOptions(DeviceReading.Auto, 0, 0, 25));
        using var reference = BrainBatch.Load(Graph);
        var device = live.Device;
        var a = Enumerable.Range(0, 3).Select(i => live.StartBrain((ulong)i + 17)).ToArray();
        var b = Enumerable.Range(0, 3).Select(i => reference.StartBrain((ulong)i + 17)).ToArray();
        var cpu = new Placement(DeviceReading.Cpu, 2, 0, 25, 0);
        var split = device.UsesGpu ? new Placement(device.Backend, 2, device.Threads, 25, 1) : cpu with { Workers = 1 };
        for (int frame = 0; frame < 24; frame++)
        {
            if (frame == 5) live.SetTrial(split, default);
            if (frame == 17) live.SetTrial(cpu, default);
            for (int i = 0; i < 3; i++)
            {
                var sensory = new CrewStimulus(.5f, .2f * i, frame == 8, new Experience((uint)i + 1, 2, frame == 8 ? 1u : 0u));
                a[i].Observe(null, sensory);
                b[i].Observe(null, sensory);
            }
            live.Submit(1);
            reference.Submit(1);
            live.FinishTrial(default);
            reference.FinishTrial(default);
            for (int i = 0; i < 3; i++)
            {
                Assert.Equal(b[i].Latest!.Value.NeuralStep, a[i].Latest!.Value.NeuralStep);
                Assert.Equal(b[i].Latest!.Value.SliceSpikes, a[i].Latest!.Value.SliceSpikes);
            }
        }
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(b[i].Memory, a[i].Memory);
        }
        Assert.Equal(800ul, live.Statistics().StepsCompleted);
    }
}
