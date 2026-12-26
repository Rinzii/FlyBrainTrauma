using System;
using System.Runtime.InteropServices;
using System.Text;

namespace FlyBrainTrauma;

[StructLayout(LayoutKind.Sequential)]
public unsafe struct DeviceReading
{
    internal const uint Cpu = 1;
    internal const uint Hip = 2;
    internal const uint Auto = 3;
    internal const uint Metal = 4;
    internal const uint Cuda = 5;

    public uint Requested;
    public uint Backend;
    public uint Fallback;
    public uint Threads;
    public uint Batch;
    public uint Queued;
    public ulong AllocatedBytes;
    public ulong TotalBytes;
    public ulong FreeBytes;
    public ulong Dispatches;
    public float KernelMs;
    public float UploadMs;
    public float DownloadMs;
    public float SyncMs;
    public float Busy;
    public float PrepareMs;
    public float FinishMs;
    public float WorkerMs;
    private fixed byte name[128];

    public string Name
    {
        get
        {
            fixed (byte* p = name)
            {
                var text = new ReadOnlySpan<byte>(p, 128);
                int length = text.IndexOf((byte)0);

                return Encoding.UTF8.GetString(length < 0 ? text : text[..length]);
            }
        }
    }

    internal readonly bool UsesGpu => IsGpu(Backend);
    internal readonly bool HasBusy => UsesGpu && Busy is >= 0f and <= 1f;

    internal static bool IsGpu(uint id) => id is Hip or Metal or Cuda;

    internal static string BackendName(uint id) => id switch
    {
        Cpu => "CPU",
        Hip => "HIP",
        Auto => "auto",
        Metal => "Metal 4",
        Cuda => "CUDA",
        _ => "unavailable"
    };

    private readonly uint Sought => Requested == Auto && OperatingSystem.IsMacOS() ? Metal : Requested;
    private readonly string Accelerator => IsGpu(Sought) ? BackendName(Sought) : "GPU";

    public readonly string Reason => Fallback switch
    {
        0 => "",
        1 => $"{Accelerator} not built for this platform",
        2 => $"{Accelerator} runtime unavailable",
        3 => Sought switch
        {
            Metal => "no Metal 4 device",
            Hip => "no gfx1030 device",
            Cuda => "no supported NVIDIA device",
            _ => "no supported GPU"
        },
        4 => $"{Accelerator} kernel could not load",
        5 => "insufficient device or staging memory",
        6 => $"connectome outside packed {Accelerator} limits",
        7 => $"{Accelerator} execution failed",
        8 => $"{Accelerator} exceeded the host budget",
        _ => $"unknown fallback {Fallback}"
    };

    internal readonly string GpuStatus()
    {
        if (!UsesGpu)
        {
            return Backend == Cpu && Threads > 0 ? $", CPU worker limit {Threads}" : "";
        }

        string load = HasBusy ? FormattableString.Invariant($"{Busy * 100.0:F1}% busy") : "GPU busy unavailable";
        string report = $", {Threads} threads, {Dispatches} dispatches, {load}";
        if (Dispatches > 0)
        {
            if (Backend is Hip or Cuda)
            {
                report += FormattableString.Invariant($", kernel {KernelMs:F2} ms, upload {UploadMs:F2} ms, download {DownloadMs:F2} ms");
            }
            else if (HasBusy || KernelMs > 0)
            {
                report += FormattableString.Invariant($", GPU {KernelMs:F2} ms");
            }

            report += FormattableString.Invariant($", sync {SyncMs:F2} ms");
        }

        report += FormattableString.Invariant($", {AllocatedBytes / 1048576.0:F1} MiB allocated");
        if (Backend is Hip or Cuda && TotalBytes != 0)
        {
            report += FormattableString.Invariant($", {FreeBytes / 1048576.0:F1}/{TotalBytes / 1048576.0:F1} MiB free");
        }

        return report;
    }

    public override string ToString()
    {
        string mode = BackendName(Backend);
        if (UsesGpu && Name is { Length: > 0 } name)
        {
            mode += $" {name}";
        }

        string reason = Fallback == 0 ? "" : $", {Reason}";

        return FormattableString.Invariant($"{mode} (requested {BackendName(Requested)}{reason}), {Batch} brains, {Queued} queued, worker {WorkerMs:F2} ms") + GpuStatus();
    }
}
