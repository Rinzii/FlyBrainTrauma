using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace FlyBrainTrauma;

internal sealed class TrialBackendException(string message) : InvalidOperationException(message);

[StructLayout(LayoutKind.Sequential)]
internal struct ScheduleReading
{
    public ulong Applied;
    public ulong Rejected;
    public ulong Migrations;
    public uint Workers;
    public uint GpuLimit;
    public uint CpuBrains;
    public uint GpuBrains;
    public float CpuMs;
    public float GpuMs;
    public float OverlapMs;
    public uint Reserve;
}

internal readonly record struct Placement(uint Backend, uint Workers, uint Threads, uint Reserve, uint GpuLimit)
{
    internal static Placement Current(BrainBatch batch)
    {
        var device = batch.Device;
        var plan = batch.Schedule;
        return new Placement(device.Backend, plan.Workers, device.UsesGpu ? device.Threads : 0, plan.Reserve, plan.GpuLimit);
    }

    public string Label(int population)
    {
        long gpu = Math.Min(population, GpuLimit);
        string gpuName = DeviceReading.BackendName(Backend);
        string split = gpu == 0 ? "CPU only" : gpu == population ? $"{gpuName} only" : $"{population - gpu} CPU + {gpu} {gpuName}";
        string threads = gpu > 0 ? $", {Threads} threads/group" : "";
        return $"{split}, {Workers} CPU workers{threads}, {Reserve}% headroom";
    }
}

public sealed unsafe partial class BrainBatch
{
    internal ScheduleReading Schedule
    {
        get
        {
            Check(ReadSchedule(engine, out var reading), "read the worker schedule");
            return reading;
        }
    }

    internal ulong ScheduleOn(Placement plan)
    {
        Check(RequestSchedule(engine, plan.Backend, plan.Workers, plan.Threads, plan.Reserve, plan.GpuLimit, out ulong ticket),
            "schedule CPU and GPU workers");
        return ticket;
    }

    internal void SetTrial(Placement plan, CancellationToken cancel)
    {
        ulong ticket = ScheduleOn(plan);
        long start = Stopwatch.GetTimestamp();
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            var reading = Schedule;
            if (reading.Applied == ticket)
            {
                return;
            }

            if (reading.Rejected == ticket)
            {
                throw new TrialBackendException($"Backend rejected during {WorkerDetail()}.");
            }

            if (Stopwatch.GetElapsedTime(start).TotalSeconds > 10)
            {
                throw new TrialBackendException($"Backend setup timed out after 10s during {WorkerDetail()}.");
            }

            Thread.Sleep(1);
        }
    }

    internal void FinishTrial(CancellationToken cancel)
    {
        long start = Stopwatch.GetTimestamp();
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            var stats = Statistics();
            if (stats.StepsCompleted >= stepsAsked) break;

            if (Stopwatch.GetElapsedTime(start).TotalSeconds > 8)
            {
                throw new TrialBackendException($"Frame timed out after 8s during {WorkerDetail()} ({stats.StepsCompleted}/{stepsAsked} steps).");
            }

            Thread.Sleep(1);
        }

        Poll();
    }

    private string WorkerDetail()
    {
        const int capacity = 256;
        byte* detail = stackalloc byte[capacity];
        Check(ReadWorkerDetail(engine, detail, capacity), "read worker diagnostics");
        return Marshal.PtrToStringUTF8((IntPtr)detail)!;
    }

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_worker_detail")]
    private static partial uint ReadWorkerDetail(IntPtr engine, byte* detail, uint capacity);

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_engine_schedule")]
    private static partial uint RequestSchedule(IntPtr engine, uint backend, uint workers, uint threads, uint reserve, uint gpuLimit, out ulong ticket);

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_schedule_read")]
    private static partial uint ReadSchedule(IntPtr engine, out ScheduleReading reading);
}
