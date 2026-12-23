using System;
using System.Diagnostics;

namespace FlyBrainTrauma;

internal static class ServerCost
{
    private static readonly long[] start = new long[(int)MeterField.Count];
    private static readonly long[] local = new long[(int)MeterField.Count];
    private static long[]? current;
    private static long allocation;
    private static long pause;
    public static ServerProfile Profile { get; } = new();

    public static void BeginFrame()
    {
        current = Profile.Enabled ? local : null;
#if FBT_PROFILE
        current ??= AppDomain.CurrentDomain.GetData("FlyBrainTrauma.Profile") as long[];
#endif
        if (current == null)
        {
            return;
        }

        allocation = GC.GetAllocatedBytesForCurrentThread();
        pause = GC.GetTotalPauseDuration().Ticks;
        Array.Clear(current);
        current[0] = Stopwatch.GetTimestamp();
        start[(int)MeterField.Mod] = current[0];
    }

    public static void Begin(MeterField field)
    {
        if (current != null)
        {
            start[(int)field] = Stopwatch.GetTimestamp();
        }
    }

    public static void PostUpdate(float dt)
    {
        if (current == local)
        {
            Profile.Record(local, Stopwatch.GetTimestamp(), GC.GetAllocatedBytesForCurrentThread() - allocation,
                (GC.GetTotalPauseDuration().Ticks - pause) / 10);
        }
        current = null;
    }

    public static void End(MeterField field)
    {
        if (current != null)
        {
            current[(int)field] += Stopwatch.GetTimestamp() - start[(int)field];
        }
    }

    public static void SpikeCount(uint spikes)
    {
        if (current != null)
        {
            current[(int)MeterField.Spikes] += spikes;
        }
    }

    internal static void RecordDevice(long[] ticks, in DeviceReading device)
    {
        ticks[(int)MeterField.Requested] = device.Requested;
        ticks[(int)MeterField.Backend] = device.Backend;
        ticks[(int)MeterField.Fallback] = device.Fallback;
        ticks[(int)MeterField.Threads] = device.Threads;
        ticks[(int)MeterField.Batch] = device.Batch;
        ticks[(int)MeterField.Queued] = device.Queued;
        ticks[(int)MeterField.AllocatedBytes] = (long)device.AllocatedBytes;
        ticks[(int)MeterField.TotalBytes] = (long)device.TotalBytes;
        ticks[(int)MeterField.FreeBytes] = (long)device.FreeBytes;
        ticks[(int)MeterField.Dispatches] = (long)device.Dispatches;
        ticks[(int)MeterField.KernelUs] = (long)Math.Round(device.KernelMs * 1000.0);
        ticks[(int)MeterField.UploadUs] = (long)Math.Round(device.UploadMs * 1000.0);
        ticks[(int)MeterField.DownloadUs] = (long)Math.Round(device.DownloadMs * 1000.0);
        ticks[(int)MeterField.SyncUs] = (long)Math.Round(device.SyncMs * 1000.0);
        ticks[(int)MeterField.BusyPpm] = device.HasBusy ? (long)Math.Round(device.Busy * 1000000.0) : -1;
        ticks[(int)MeterField.PrepareUs] = (long)Math.Round(device.PrepareMs * 1000.0);
        ticks[(int)MeterField.FinishUs] = (long)Math.Round(device.FinishMs * 1000.0);
        ticks[(int)MeterField.WorkerUs] = (long)Math.Round(device.WorkerMs * 1000.0);
    }

    internal static void RecordRegions(long[] ticks, RegionalCounts regions)
    {
        ticks[(int)MeterField.RegionalActive] = regions.Active;
        ticks[(int)MeterField.RegionalSuspended] = regions.Suspended;
        ticks[(int)MeterField.RegionalArchived] = regions.Archived;
        ticks[(int)MeterField.RegionalLoading] = regions.Loading;
        ticks[(int)MeterField.RegionalFailed] = regions.Failed;
        ticks[(int)MeterField.RegionalTotal] = regions.Total;
    }

    public static void EndFrame(BrainBatch engine, int count, RegionalCounts regions)
    {
        if (current == null)
        {
            return;
        }

        var stats = engine.Statistics();
        current[(int)MeterField.Bound] = count;
        current[(int)MeterField.Learning] = engine.Learning ? 1 : 0;
        current[(int)MeterField.LagSteps] = (long)engine.LagSteps;
        current[(int)MeterField.WaitUs] = count == 0 ? 0 : (long)(engine.WaitMs * 1000);
        current[(int)MeterField.Frames] = (long)stats.FramesSubmitted;
        current[(int)MeterField.Refused] = (long)stats.FramesRefused;
        current[(int)MeterField.Steps] = (long)stats.StepsCompleted;
        current[(int)MeterField.Owed] = (long)stats.StepsOwed;
        current[(int)MeterField.Slices] = (long)stats.SlicesCompleted;
        current[(int)MeterField.NativeUs] = (long)(stats.SliceWallMsTotal * 1000);
        RecordDevice(current, engine.Device);
        RecordRegions(current, regions);
#if FBT_PROFILE
        current[(int)MeterField.SaveUs] = System.Threading.Interlocked.Read(ref BrainLibrary.Binding.SaveMicroseconds);
        current[(int)MeterField.SaveBytes] = System.Threading.Interlocked.Read(ref BrainLibrary.Binding.SavedBytes);
#endif
        End(MeterField.Mod);
    }
}
