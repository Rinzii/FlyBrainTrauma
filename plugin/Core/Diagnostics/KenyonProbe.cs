using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FlyBrainTrauma;

public sealed unsafe partial class BrainBatch
{
    public sealed partial class Slot
    {
        internal KenyonProbe? ObserveKenyon()
        {
            long[] ids = new long[ActivityMatrix.Cells];
            fixed (long* bodies = ids)
            {
                uint status = StartActivity(batch.engine, Id, (uint)ids.Length, bodies, out var capture);
                if (status == WrongState)
                {
                    return null;
                }

                Check(status, "observe Kenyon cells");
                return new KenyonProbe(capture, ids);
            }
        }
    }

    internal sealed class KenyonProbe : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal long[] BodyIds { get; }
        internal bool Ended { get; private set; }

        internal KenyonProbe(IntPtr capture, long[] ids) : base(true)
        {
            SetHandle(capture);
            BodyIds = ids;
        }

        protected override bool ReleaseHandle()
        {
            FreeActivity(handle);
            return true;
        }

        internal bool TryRead(Span<uint> counts, out ulong step, out uint steps, out uint missed)
        {
            fixed (uint* spikes = counts)
            {
                uint status = ReadActivity(this, spikes, (uint)counts.Length, out step, out steps, out missed);
                if (status is CapacityReached or WrongState)
                {
                    Ended = status == WrongState;
                    return false;
                }

                Check(status, "read Kenyon cell spikes");
                return true;
            }
        }
    }

    internal static uint Correlate(uint backend, ReadOnlySpan<float> readings, int cells, Span<float> correlations)
    {
        if (cells <= 0 || readings.Length % cells != 0 || correlations.Length != checked(cells * cells))
        {
            throw new ArgumentException("Invalid correlation matrix dimensions");
        }

        fixed (float* rows = readings, matrix = correlations)
        {
            Check(CorrelateActivity(backend, rows, (uint)cells, (uint)(readings.Length / cells), matrix, out uint used), "correlate spike counts");
            return used;
        }
    }

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_activity_start")]
    private static partial uint StartActivity(IntPtr engine, ulong id, uint cells, long* bodyIds, out IntPtr capture);

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_activity_read")]
    private static partial uint ReadActivity(KenyonProbe capture, uint* counts, uint cells, out ulong step, out uint steps, out uint missed);

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_activity_free")]
    private static partial void FreeActivity(IntPtr capture);

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_correlate")]
    private static partial uint CorrelateActivity(uint backend, float* rows, uint cells, uint samples, float* matrix, out uint used);
}
