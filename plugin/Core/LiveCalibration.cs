using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FlyBrainTrauma;

internal sealed class LiveCalibration : IDisposable
{
    private readonly BrainBatch engine;
    private readonly string graph;
    private readonly string file;
    private readonly string machine;
    private readonly Stopwatch elapsed = Stopwatch.StartNew();
    private ComputeOptions settings;
    private CancellationTokenSource? cancellation;
    private Task<Calibration>? running;
    private Task? writing;
    private Calibration? saved;
    private Calibration? candidate;
    private BenchmarkTiming? selected;
    private Placement previous;
    private ulong ticket;
    private double nextReport;
    private double nextBalance;
    private volatile string status = "No benchmark saved.";
    private bool resetting;
    private bool rollingBack;
    private bool saveAfterApply;
    private volatile int restMs;
    private double lastTick;

    internal LiveCalibration(BrainBatch batch, string graphPath, string root, ComputeOptions options)
    {
        engine = batch;
        graph = graphPath;
        settings = options;
        file = Path.Combine(root, "Profiles", $"calibration-{typeof(LiveCalibration).Assembly.GetName().Name}.json");
        var stats = batch.Statistics();
        machine = string.Join("|", AbiCheck.Run().Message, typeof(LiveCalibration).Module.ModuleVersionId,
            stats.GraphChecksum, stats.MotorMapHash, RuntimeInformation.OSDescription, RuntimeInformation.ProcessArchitecture,
            Environment.ProcessorCount, Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"), batch.Device.Name,
            Environment.GetEnvironmentVariable("FBT_WORKERS"), Environment.GetEnvironmentVariable("FBT_METAL_THREADS"),
            Environment.GetEnvironmentVariable("FBT_HIP_THREADS"), Environment.GetEnvironmentVariable("FBT_CUDA_THREADS"),
            Environment.GetEnvironmentVariable("FBT_QUEUE_FRAMES"));

        try
        {
            if (!File.Exists(file)) return;

            if (JsonSerializer.Deserialize<Calibration>(File.ReadAllBytes(file)) is not { } profile) return;

            if (profile.Fingerprint != Fingerprint || profile.Trials.Length == 0 ||
                profile.Trials.Any(t => t.Population < 1 || t.Frames < 1 || t.MeanMs <= 0 || !double.IsFinite(t.Score)))
            {
                status = "Server or settings changed. Run fbt benchmark again.";
                return;
            }

            saved = profile;
            Begin(profile, 5, false);
        }
        catch (Exception e)
        {
            saved = null;
            status = $"Ignored saved calibration. {e.Message}";
        }
    }

    private string Fingerprint => $"{machine}|{settings}|{settings.Requested}";
    internal bool Busy => running != null || ticket != 0 || writing != null;
    internal string Status => status;

    internal string Summary
    {
        get
        {
            var report = engine.Schedule;
            return $"{report.CpuBrains} CPU, {report.GpuBrains} GPU, {report.Workers} workers, GPU cap {report.GpuLimit}, overlap {report.OverlapMs:F2} ms, migrations {report.Migrations}.";
        }
    }

    internal void Configure(ComputeOptions options)
    {
        if (Busy) throw new InvalidOperationException("Wait for the benchmark or cancel it first.");

        engine.Configure(options);
        settings = options;
        saved = null;
        selected = null;
        status = "Manual simulation settings active.";
    }

    internal string Command(string mode, int population, int seconds = 35)
    {
        if (mode == "status") return $"{status} {Summary}";

        if (mode == "cancel")
        {
            if (running == null) return "No calibration running.";

            cancellation!.Cancel();
            return "Canceling benchmark.";
        }

        if (Busy) return status;

        try
        {
            if (mode is "apply" or "auto" && saved != null)
                return Begin(saved, population, false);

            if (mode == "apply") return "Run fbt benchmark first.";

            if (mode == "reset")
            {
                previous = Placement.Current(engine);
                var backend = settings.Requested;
                var plan = new Placement(backend, settings.Workers, settings.Threads, settings.Reserve, backend == DeviceReading.Cpu ? 0u : 512u);
                ticket = engine.ScheduleOn(plan);
                resetting = true;
                return status = "Restoring configured backend.";
            }

            if (mode is not ("" or "full" or "auto"))
                return "fbt benchmark [full|status|cancel|apply|reset]";

            int budget = mode == "full" ? 120 : seconds;
            var prior = Placement.Current(engine);
            string key = Fingerprint;
            var token = cancellation = new CancellationTokenSource();
            nextReport = elapsed.Elapsed.TotalSeconds + 5;
            status = $"Calibrating the server on disposable brains, about {budget}s. Settings apply automatically. Use fbt benchmark cancel.";
            running = Task.Run(() => ServerBenchmark.Run(graph, key, prior, population > 0 ? population : 5,
                budget, message => status = message, token.Token, () => restMs), token.Token);
            return status;
        }
        catch (Exception e)
        {
            return status = $"Benchmark failed. {e.Message}";
        }
    }

    private string Begin(Calibration profile, int population, bool persist)
    {
        var winner = profile.Best(population > 0 ? population : 5);
        previous = Placement.Current(engine);
        if (engine.Device.Requested == DeviceReading.Auto && previous.GpuLimit > 0)
            previous = previous with { Backend = DeviceReading.Auto };

        var plan = winner.Plan;
        if (plan.GpuLimit > 0) plan = plan with { Backend = DeviceReading.Auto };

        ticket = engine.ScheduleOn(plan);
        candidate = profile;
        selected = winner;
        resetting = false;
        saveAfterApply = persist;
        return status = $"Applying {profile.Report(winner)}";
    }

    internal string? Tick(int population)
    {
        double now = elapsed.Elapsed.TotalSeconds;
        try
        {
            if (running != null)
            {
                if (!running.IsCompleted)
                {
                    bool late = now - lastTick > .020 || engine.WaitMs > 1 || engine.LagSteps > 68;
                    lastTick = now;
                    restMs = population == 0 ? 0 : late ? 16 : 5;

                    if (now < nextReport) return null;

                    nextReport = now + 5;
                    return status;
                }

                var completed = running;
                running = null;
                bool stopped = cancellation!.IsCancellationRequested;
                cancellation.Dispose();
                cancellation = null;
                if (stopped || completed.IsCanceled) return status = "Benchmark canceled. Previous settings retained.";

                return Begin(completed.GetAwaiter().GetResult(), population, true);
            }

            if (writing != null)
            {
                if (!writing.IsCompleted) return null;

                var done = writing;
                writing = null;
                done.GetAwaiter().GetResult();
                return Accept(now);
            }

            if (ticket != 0)
            {
                var reading = engine.Schedule;
                if (reading.Rejected == ticket)
                {
                    ticket = 0;
                    candidate = null;
                    selected = null;
                    resetting = false;
                    bool rollback = rollingBack;
                    rollingBack = false;
                    return status = rollback ? "Rollback rejected. Check fbt backend." : "Placement rejected. Previous configuration retained.";
                }

                if (reading.Applied != ticket) return null;

                ticket = 0;
                if (rollingBack)
                {
                    rollingBack = false;
                    return status += " Previous settings restored.";
                }

                if (!resetting && selected != null && engine.Device.Backend != selected.Plan.Backend)
                    throw new InvalidOperationException("Selected device unavailable. Restoring previous settings.");

                if (resetting || saveAfterApply)
                {
                    var profile = resetting ? null : candidate;
                    writing = Task.Run(() => Store(profile));
                    return null;
                }

                return Accept(now);
            }

            if (saved != null && population > 0 && now >= nextBalance)
            {
                nextBalance = now + 15;
                var best = saved.Best(population);
                if (best.Plan != selected?.Plan && engine.Device.Fallback == 0)
                    return Begin(saved, population, false);
            }

            return null;
        }
        catch (Exception e)
        {
            status = $"Benchmark failed. {e.Message}";
            if (candidate != null || resetting)
            {
                candidate = null;
                resetting = false;
                selected = null;
                ticket = engine.ScheduleOn(previous);
                rollingBack = true;
            }

            return status;
        }
    }

    private string Accept(double now)
    {
        nextBalance = now + 15;
        if (resetting)
        {
            resetting = false;
            saved = null;
            selected = null;
            return status = "Calibration cleared. Configured backend restored.";
        }

        saved = candidate!;
        candidate = null;
        return status = $"Applied {saved.Report(selected!)} Saved on this server.";
    }

    private void Store(Calibration? profile)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string pending = file + ".pending";
        using (var output = File.Create(pending))
        {
            JsonSerializer.Serialize(output, profile);
            output.Flush(true);
        }

        File.Move(pending, file, true);
    }

    public void Dispose()
    {
        cancellation?.Cancel();
    }
}
