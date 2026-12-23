using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace FlyBrainTrauma;

internal sealed record BenchmarkTiming(int Population, Placement Plan, double MeanMs, double P95Ms, double OverlapMs, int Frames)
{
    internal double Score => MeanMs + Math.Max(0, P95Ms - 1000d / 60);
}

internal sealed record Calibration(string Fingerprint, BenchmarkTiming[] Trials)
{
    internal BenchmarkTiming Best(int population)
    {
        int size = Trials.MinBy(t => Math.Abs(t.Population - population))!.Population;
        return Trials.Where(t => t.Population == size).MinBy(t => t.Score)!;
    }

    internal string Report(BenchmarkTiming winner)
    {
        var prior = Trials.First(t => t.Population == winner.Population);
        double gain = (prior.MeanMs / winner.MeanMs - 1) * 100;
        return $"{winner.Plan.Label(winner.Population)}. {winner.Population} test brains, {prior.MeanMs:F2} to {winner.MeanMs:F2} ms/update, p95 {winner.P95Ms:F2} ms, throughput {gain:+0.0;-0.0;0}%, overlap {winner.OverlapMs:F2} ms.";
    }
}

internal static class ServerBenchmark
{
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
        using var batch = BrainBatch.Load(graph, new ComputeOptions(DeviceReading.Auto, 0, 0, reserve));
        var device = batch.Device;
        uint workers = batch.Schedule.Workers;
        var slots = new List<BrainBatch.Slot>();
        for (int index = 0; index < sizes.Length; index++)
        {
            int count = sizes[index];
            if (index > 0 && timer.Elapsed.TotalSeconds >= seconds) break;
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

            var plans = new List<Placement> { prior with { GpuLimit = Math.Min(prior.GpuLimit, (uint)count) } };
            var cpu = new Placement(DeviceReading.Cpu, workers, 0, reserve, 0);
            plans.Add(cpu);
            if (count > 1) plans.Add(cpu with { Workers = Math.Max(1, workers / 2) });
            if (device.UsesGpu)
            {
                var gpu = new Placement(device.Backend, workers, device.Threads, reserve, (uint)count);
                plans.Add(gpu);
                if (count > 1) plans.Add(gpu with { GpuLimit = (uint)count / 2 });
                if (count >= 4) plans.Add(gpu with { GpuLimit = (uint)count / 4 });
            }

            var samples = plans.Distinct().ToDictionary(p => p, _ => new Sample());
            double until = (double)seconds * (index + 1) / sizes.Length;
            int? expected = null;
            do
            {
                foreach (var (plan, sample) in samples)
                {
                    cancel.ThrowIfCancellationRequested();
                    progress($"Benchmark {Math.Min(99, (int)(100 * timer.Elapsed.TotalSeconds / seconds))}%, about {Math.Max(1, seconds - (int)timer.Elapsed.TotalSeconds)}s left. {count} brains, {plan.Label(count)}.");
                    batch.ResetAll();
                    batch.SetTrial(plan, cancel);
                    int digest = RunFrames(batch, slots, sample, plan, cancel, rest);
                    expected ??= digest;
                    if (digest != expected) throw new InvalidOperationException("Neural replay differed across placements.");
                }
            }
            while (timer.Elapsed.TotalSeconds < until);
            foreach (var (plan, sample) in samples) measurements.Add(sample.Measure(count, plan));
        }
        return new Calibration(fingerprint, measurements.ToArray());
    }

    private static int RunFrames(BrainBatch batch, List<BrainBatch.Slot> slots, Sample sample, Placement plan,
        CancellationToken cancel, Func<int>? rest)
    {
        var digest = new HashCode();
        for (int frame = 0; frame < 15; frame++)
        {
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
                throw new InvalidOperationException("Trial backend fell back during measurement.");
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
