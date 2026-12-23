using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FlyBrainTrauma;

internal sealed class ServerProfile
{
    public const int Capacity = 7200;
    private const int DeviceStart = 23;
    private const int SnapshotFields = (int)MeterField.RegionalTotal - (int)MeterField.Requested + 1;
    private const int Width = DeviceStart + SnapshotFields;
    private const string Header = "start_us,pre_to_post_us,mod_us,index_us,sense_us,look_us,work_us,history_us,submit_us,wait_us,poll_us,apply_us,action_us,navigation_us,bound,learning,lag_steps,steps_done,steps_owed,slices_wall_us,delivered_spikes,thread_bytes,gc_pause_us," +
        "requested,backend,fallback,threads,batch,queued,allocated_bytes,total_bytes,free_bytes,dispatches,kernel_us,upload_us,download_us,sync_us,busy_ppm,prepare_us,finish_us,worker_us," +
        "regional_active,regional_suspended,regional_archived,regional_loading,regional_failed,regional_total";
    private long[]? samples;
    private long first;
    private int count;
    private int next;
    private Task? saving;

    public bool Enabled { get; private set; }
    public int Count => count;
    public string Root { get; set; } = "";

    public void Record(long[] ticks, long now, long allocation, long pause)
    {
        if (!Enabled || ticks[0] == 0)
        {
            return;
        }

        long Micros(long stamp) => (long)(stamp * (1000000.0 / Stopwatch.Frequency));
        int at = next * Width;
        long[] ring = samples!;
        if (count == 0)
        {
            first = ticks[0];
        }

        ring[at] = Micros(ticks[0] - first);
        ring[at + 1] = Micros(now - ticks[0]);
        ring[at + 2] = Micros(ticks[(int)MeterField.Mod]);
        ring[at + 3] = Micros(ticks[(int)MeterField.Index]);
        ring[at + 4] = Micros(ticks[(int)MeterField.Sense]);
        ring[at + 5] = Micros(ticks[(int)MeterField.Look]);
        ring[at + 6] = Micros(ticks[(int)MeterField.Scan]);
        ring[at + 7] = Micros(ticks[(int)MeterField.History]);
        ring[at + 8] = Micros(ticks[(int)MeterField.Submit]);
        ring[at + 9] = ticks[(int)MeterField.WaitUs];
        ring[at + 10] = Micros(ticks[(int)MeterField.Poll]);
        ring[at + 11] = Micros(ticks[(int)MeterField.Apply]);
        ring[at + 12] = Micros(ticks[(int)MeterField.Action]);
        ring[at + 13] = Micros(ticks[(int)MeterField.Navigate]);
        ring[at + 14] = ticks[(int)MeterField.Bound];
        ring[at + 15] = ticks[(int)MeterField.Learning];
        ring[at + 16] = ticks[(int)MeterField.LagSteps];
        ring[at + 17] = ticks[(int)MeterField.Steps];
        ring[at + 18] = ticks[(int)MeterField.Owed];
        ring[at + 19] = ticks[(int)MeterField.NativeUs];
        ring[at + 20] = ticks[(int)MeterField.Spikes];
        ring[at + 21] = allocation;
        ring[at + 22] = pause;
        Array.Copy(ticks, (int)MeterField.Requested, ring, at + DeviceStart, SnapshotFields);

        next = (next + 1) % Capacity;
        count = Math.Min(Capacity, count + 1);
    }

    private int Row(int index) => ((next - count + index + Capacity) % Capacity) * Width;

    public void Stop() => Enabled = false;

    public string Run(string option)
    {
        switch (option)
        {
            case "on":
                if (!Enabled)
                {
                    count = next = 0;
                    samples ??= new long[Width * Capacity];
                    Enabled = true;
                }
                break;
            case "off":
                Stop();
                break;
            case "reset":
                count = next = 0;
                break;
            case "save":
                return Save();
            case "":
            case "status":
                break;
            default:
                return "fbt profile [on|off|status|reset|save]";
        }

        string status = Enabled ? "on" : "off";
        if (count == 0)
        {
            return $"profile {status}, 0 updates";
        }

        if (count == 1)
        {
            return $"profile {status}, 1 update, {LatestStatus()}";
        }

        var ring = samples!;
        var work = new long[count];
        long waits = 0;
        long allocated = 0;
        for (int i = 0; i < count; ++i)
        {
            int offset = Row(i);
            work[i] = ring[offset+1];
            waits += ring[offset+9];
            allocated += ring[offset+21];
        }

        Array.Sort(work);
        double rate = 1000000.0 * (count-1) / Math.Max(1, ring[Row(count-1)]-ring[Row(0)]);
        double Percentile(double p) => work[(int)Math.Ceiling(p * count) - 1] / 1000.0;
        int missed = work.Count(static t => t > 16666);
        string report = FormattableString.Invariant($"profile {status}, {count} updates, {rate:F2} UPS, pre/post mean {work.Average()/1000:F2}, p95 {Percentile(0.95):F2}, p99 {Percentile(0.99):F2} ms, {missed} late, mean queue wait {waits/(count*1000.0):F2} ms, {allocated/count} B/update on game thread");
        report += $", {LatestStatus()}";

        return saving is { IsFaulted: true } ? $"{report}, save failed ({saving.Exception!.GetBaseException().Message})" : report;
    }

    private string LatestStatus()
    {
        int start = Row(count - 1) + DeviceStart;
        long Read(MeterField field) => samples![start + (int)field - (int)MeterField.Requested];
        double Ms(MeterField field) => Read(field) / 1000.0;
        var device = new DeviceReading
        {
            Backend = (uint)Read(MeterField.Backend),
            Requested = (uint)Read(MeterField.Requested),
            Fallback = (uint)Read(MeterField.Fallback),
            Threads = (uint)Read(MeterField.Threads),
            Dispatches = (ulong)Read(MeterField.Dispatches),
            Busy = Read(MeterField.BusyPpm) / 1000000f,
            KernelMs = (float)Ms(MeterField.KernelUs),
            UploadMs = (float)Ms(MeterField.UploadUs),
            DownloadMs = (float)Ms(MeterField.DownloadUs),
            SyncMs = (float)Ms(MeterField.SyncUs),
            AllocatedBytes = (ulong)Read(MeterField.AllocatedBytes),
            TotalBytes = (ulong)Read(MeterField.TotalBytes),
            FreeBytes = (ulong)Read(MeterField.FreeBytes)
        };
        string report = $"latest {DeviceReading.BackendName(device.Backend)} (requested {DeviceReading.BackendName(device.Requested)})";
        if (device.Fallback != 0)
        {
            report += $", {device.Reason}";
        }

        report += FormattableString.Invariant($", batch {Read(MeterField.Batch)}, {Read(MeterField.Queued)} queued, worker {Ms(MeterField.WorkerUs):F2} ms, prepare {Ms(MeterField.PrepareUs):F2} ms, finish {Ms(MeterField.FinishUs):F2} ms");
        report += $", regional {Read(MeterField.RegionalActive)} active, {Read(MeterField.RegionalSuspended)} suspended, {Read(MeterField.RegionalArchived)} archived, {Read(MeterField.RegionalLoading)} loading, {Read(MeterField.RegionalFailed)} failed, {Read(MeterField.RegionalTotal)} total";
        return report + device.GpuStatus();
    }

    private string Save()
    {
        if (count == 0)
        {
            return "No profile samples to save";
        }

        if (saving is { IsCompleted: false })
        {
            return "A profile save is pending";
        }

        string path = Path.Combine(Root, $"profile-{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}-{Guid.NewGuid():N}.csv");
        var copy = new long[count * Width];
        for (int i = 0; i < count; ++i)
        {
            Array.Copy(samples!, Row(i), copy, i * Width, Width);
        }

        saving = Task.Run(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var writer = new StreamWriter(new FileStream(path, FileMode.CreateNew));
            writer.WriteLine(Header);
            for (int i = 0; i < copy.Length; i += Width)
            {
                writer.Write(copy[i].ToString(CultureInfo.InvariantCulture));
                for (int j = 1; j < Width; ++j)
                {
                    writer.Write(',');
                    writer.Write(copy[i+j].ToString(CultureInfo.InvariantCulture));
                }
                writer.WriteLine();
            }
        });

        return $"Queued profile export to {path}";
    }

    public void Finish()
    {
        Stop();
        saving?.GetAwaiter().GetResult();
    }
}
