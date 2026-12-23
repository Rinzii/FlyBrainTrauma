using System;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace FlyBrainTrauma;

public sealed unsafe partial class BrainBatch
{
    public bool Learning { get; set; } = true;

    public sealed partial class Slot
    {
        public ulong BrainId => Id;
        public MemoryReading Memory
        {
            get
            {
                Check(ReadMemory(batch.engine, Id, out var reading), "read memory");

                return reading;
            }
        }

        internal Snapshot Snapshot(bool load)
        {
            Check(StartSnapshot(batch.engine, Id, load ? 1u : 0u, out var handle), "start a checkpoint");

            return new Snapshot(handle);
        }

        internal void Install(Snapshot snapshot)
        {
            Check(InstallSnapshot(batch.engine, snapshot.DangerousGetHandle()), "restore a checkpoint");
            GC.KeepAlive(snapshot);
            ClearHistory();
        }
    }

    internal sealed class Snapshot : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal Snapshot(IntPtr handle) : base(true) => SetHandle(handle);

        protected override bool ReleaseHandle()
        {
            FreeSnapshot(handle);
            return true;
        }

        internal byte[] Capture()
        {
            while (true)
            {
                uint status = ReadSnapshot(handle, out byte* source, out uint size);
                if (status == CapacityReached)
                {
                    Thread.Sleep(1);
                    continue;
                }

                Check(status, "capture neural state");
                byte[] state = new ReadOnlySpan<byte>(source, checked((int)size)).ToArray();
                GC.KeepAlive(this);

                return state;
            }
        }

        internal void Decode(ReadOnlySpan<byte> state)
        {
            fixed (byte* source = state)
            {
                Check(DecodeSnapshot(handle, source, (uint)state.Length), "decode neural state");
            }

            GC.KeepAlive(this);
        }
    }

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_memory_read")]
    private static partial uint ReadMemory(IntPtr engine, ulong id, out MemoryReading reading);

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_snapshot_start")]
    private static partial uint StartSnapshot(IntPtr engine, ulong id, uint loading, out IntPtr snapshot);

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_snapshot_read")]
    private static partial uint ReadSnapshot(IntPtr snapshot, out byte* source, out uint size);

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_snapshot_decode")]
    private static partial uint DecodeSnapshot(IntPtr snapshot, byte* source, uint size);

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_snapshot_install")]
    private static partial uint InstallSnapshot(IntPtr engine, IntPtr snapshot);

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_snapshot_free")]
    private static partial void FreeSnapshot(IntPtr snapshot);
}
