using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FlyBrainTrauma;

internal sealed record BenchmarkTiming(int Population, Placement Plan, double MeanMs, double P95Ms, double OverlapMs, int Frames)
{
    private const double FrameMs = 1000d / 60;

    internal double Score => MeanMs + Math.Max(0, P95Ms - FrameMs);
    internal bool KeepsUp => P95Ms <= FrameMs * (100 - Plan.Reserve) / 100;
    internal long CpuBrains => Math.Max(0, Population - Plan.GpuLimit);
}

internal sealed record Calibration(string Fingerprint, BenchmarkTiming[] Trials, string? Warning = null)
{
    internal BenchmarkTiming Best(int population)
    {
        int size = Trials.MinBy(t => Math.Abs(t.Population - population))!.Population;

        return Trials.Where(t => t.Population == size).MinBy(t => (t.KeepsUp ? t.CpuBrains : long.MaxValue, t.Score))!;
    }

    internal string Report(BenchmarkTiming winner)
    {
        if (Warning != null)
            return $"{winner.Plan.Label(winner.Population)}. {winner.Population} test brains, {winner.MeanMs:F2} ms/update, p95 {winner.P95Ms:F2} ms. {Warning}";

        var prior = Trials.First(t => t.Population == winner.Population);

        return $"{winner.Plan.Label(winner.Population)}. {winner.Population} test brains, {winner.Population - winner.CpuBrains} off the CPU, {prior.MeanMs:F2} to {winner.MeanMs:F2} ms/update, p95 {winner.P95Ms:F2} ms, overlap {winner.OverlapMs:F2} ms.";
    }
}

internal static class ServerBenchmark
{
    private static int acceleratorInUse;

    private sealed class Sample
    {
        internal readonly List<double> Frames = new();
        internal double Overlap;

        internal BenchmarkTiming Measure(int count, Placement plan)
        {
            Frames.Sort();
            return new(count, plan, Frames.Average(), Frames[(int)Math.Ceiling(Frames.Count * .95) - 1], Overlap / Frames.Count, Frames.Count);
        }
    }

    internal static Calibration Run(string graph, string fingerprint, Placement prior, int population,
        int seconds, Action<string> progress, CancellationToken cancel, Func<int>? rest = null)
    {
        var timer = Stopwatch.StartNew();
        int current = Math.Clamp(population, 1, seconds > 60 ? 64 : 16);
        int[] sizes = (seconds > 60 ? new[] { current, 1, 5, 10, 16, 32, 64 } : new[] { current, 1, 5, 10 }).Distinct().ToArray();
        var measurements = new List<BenchmarkTiming>();
        uint reserve = prior.Reserve == 0 ? 25u : prior.Reserve;
        var options = new ComputeOptions(DeviceReading.Cpu, 0, 0, reserve);
        using var baseline = BrainBatch.Load(graph, options);
        var cpu = new Placement(DeviceReading.Cpu, baseline.Schedule.Workers, 0, reserve, 0);

        var cpuSlots = new List<BrainBatch.Slot>();
        var gpuSlots = new List<BrainBatch.Slot>();
        BrainBatch? accelerator = null;
        DeviceReading device = default;
        string? warning = null;
        bool acquired = Interlocked.CompareExchange(ref acceleratorInUse, 1, 0) == 0;
        try
        {
            if (acquired)
            {
                cancel.ThrowIfCancellationRequested();
                accelerator = BrainBatch.Load(graph, options);
                try
                {
                    accelerator.SetTrial(cpu with { Backend = DeviceReading.Auto, GpuLimit = BrainBatch.MaxBrains }, cancel);
                    device = accelerator.Device;
                    if (!device.UsesGpu && (prior.Backend != DeviceReading.Cpu || device.Fallback >= 4))
                        warning = $"Skipped GPU trials. {device.Reason}.";
                }
                catch (TrialBackendException error)
                {
                    warning = $"Skipped accelerator setup. {error.Message}";
                }
            }
            else
            {
                warning = "Skipped GPU trials while the previous accelerator is still busy.";
            }

            for (int index = 0; index < sizes.Length; index++)
            {
                int count = sizes[index];
                if (index > 0 && timer.Elapsed.TotalSeconds >= seconds) break;

                var samples = Plans(prior, cpu, device, count).Distinct().ToDictionary(p => p, _ => new Sample());
                double until = (double)seconds * (index + 1) / sizes.Length;
                int? expected = null;
                do
                {
                    foreach (var (plan, sample) in samples)
                    {
                        cancel.ThrowIfCancellationRequested();
                        bool gpu = plan.Backend != DeviceReading.Cpu;
                        if (gpu && warning != null) continue;

                        var batch = gpu ? accelerator! : baseline;
                        var slots = gpu ? gpuSlots : cpuSlots;
                        Resize(batch, slots, count, cancel);

                        string placement = $"{count} brains, {plan.Label(count)}";
                        string status = $"Benchmark {Math.Min(99, (int)(100 * timer.Elapsed.TotalSeconds / seconds))}%, about {Math.Max(1, seconds - (int)timer.Elapsed.TotalSeconds)}s left. {placement}.";
                        progress(warning == null ? status : $"{status} {warning}");

                        int frame = 0;
                        int digest;
                        try
                        {
                            batch.ResetAll();
                            batch.SetTrial(plan, cancel);
                            digest = RunFrames(batch, slots, sample, plan, cancel, rest, ref frame);
                        }
                        catch (TrialBackendException error) when (gpu)
                        {
                            cancel.ThrowIfCancellationRequested();
                            string stage = frame == 0 ? "before frame 1" : $"frame {frame}";
                            warning = $"Skipped {DeviceReading.BackendName(plan.Backend)}. {placement}, {stage}. {error.Message}";
                            measurements.RemoveAll(t => t.Plan.Backend != DeviceReading.Cpu);
                            progress(warning);
                            continue;
                        }

                        expected ??= digest;
                        if (digest != expected) throw new InvalidOperationException("Neural replay differed across placements.");
                    }
                }
                while (timer.Elapsed.TotalSeconds < until);

                foreach (var (plan, sample) in samples)
                {
                    if ((warning == null || plan.Backend == DeviceReading.Cpu) && sample.Frames.Count > 0)
                        measurements.Add(sample.Measure(count, plan));
                }
            }
        }
        finally
        {
            if (acquired)
            {
                if (accelerator == null)
                {
                    Volatile.Write(ref acceleratorInUse, 0);
                }
                else if (!Task.Run(() => RetireAccelerator(accelerator)).Wait(2000))
                {
                    measurements.RemoveAll(t => t.Plan.Backend != DeviceReading.Cpu);
                    warning ??= "Skipped GPU trials because accelerator shutdown timed out.";
                }
            }
        }

        cancel.ThrowIfCancellationRequested();
        return new Calibration(fingerprint, measurements.ToArray(), warning);
    }

    private static async Task RetireAccelerator(BrainBatch batch)
    {
        while (!batch.TryShutdown(100))
            await Task.Delay(1000).ConfigureAwait(false);

        Volatile.Write(ref acceleratorInUse, 0);
    }

    private static void Resize(BrainBatch batch, List<BrainBatch.Slot> slots, int count, CancellationToken cancel)
    {
        while (slots.Count < count)
        {
            cancel.ThrowIfCancellationRequested();
            slots.Add(batch.StartBrain((ulong)slots.Count + 427));
        }

        while (slots.Count > count)
        {
            slots[^1].Dispose();
            slots.RemoveAt(slots.Count - 1);
        }
    }

    private static IEnumerable<Placement> Plans(Placement prior, Placement cpu, DeviceReading device, int count)
    {
        yield return prior with { GpuLimit = Math.Min(prior.GpuLimit, (uint)count) };
        yield return cpu;

        if (count > 1) yield return cpu with { Workers = Math.Max(1, cpu.Workers / 2) };

        if (!device.UsesGpu) yield break;

        var gpu = cpu with { Backend = device.Backend, Threads = device.Threads, GpuLimit = (uint)count };
        yield return gpu;

        if (count > 1) yield return gpu with { GpuLimit = (uint)count / 2 };

        if (count >= 4) yield return gpu with { GpuLimit = (uint)count / 4 };
    }

    private static int RunFrames(BrainBatch batch, List<BrainBatch.Slot> slots, Sample sample, Placement plan,
        CancellationToken cancel, Func<int>? rest, ref int trialFrame)
    {
        var digest = new HashCode();
        for (int frame = 0; frame < 15; frame++)
        {
            trialFrame = frame + 1;
            cancel.ThrowIfCancellationRequested();
            for (int i = 0; i < slots.Count; i++)
            {
                int phase = (frame + i) % 12;
                Stimulus? danger = phase >= 9 ? new Stimulus(3, 2f, 3f, 28f, 80f, i % 2 == 0 ? 40f : -40f, .8f) : null;
                slots[i].Observe(danger, phase < 3 ? default : new CrewStimulus(.4f, .8f, phase == 7,
                    new Experience((uint)i + 1, (uint)i + 9, phase == 7 ? 1u : 0u)));
            }

            batch.Submit(1);
            batch.FinishTrial(cancel);
            var reading = batch.Device;
            var schedule = batch.Schedule;
            if (reading.Backend != plan.Backend || schedule.GpuBrains != Math.Min(plan.GpuLimit, (uint)slots.Count))
                throw new TrialBackendException(reading.Fallback == 0 ? "Trial backend fell back during measurement." : reading.Reason);

            if (frame >= 3)
            {
                sample.Frames.Add(reading.WorkerMs);
                sample.Overlap += schedule.OverlapMs;
            }

            foreach (var slot in slots)
            {
                var command = slot.Latest ?? throw new InvalidOperationException("Missing trial command.");
                digest.Add(command.SliceSpikes);
                digest.Add(command.NeuralStep);
                digest.Add(command.Approach);
                digest.Add(command.Turn);
                digest.Add(command.Thrust);
            }

            if (rest != null) Thread.Sleep(rest());
        }

        foreach (var slot in slots)
        {
            var memory = slot.Memory;
            digest.Add(memory.Modified);
            digest.Add(memory.Pairings);
            digest.Add(memory.Labile);
            digest.Add(memory.Stable);
        }
        return digest.ToHashCode();
    }
}
