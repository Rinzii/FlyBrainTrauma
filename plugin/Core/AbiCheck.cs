using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace FlyBrainTrauma;

public readonly record struct AbiReport(bool Passed, string Message);

public static partial class AbiCheck
{
    public const string LibraryName = "fbt";
    public const uint ExpectedAbiVersion = 1;
    public const uint ExpectedMemoryVersion = 1;

    internal delegate uint LayoutQuery(RecordType type, out uint size, out uint alignment);

    public static AbiReport Run() => Run(NativeAbiVersion, NativeLayout, NativeBuildId, NativeMemoryVersion);

    internal static AbiReport Run(Func<uint> abiVersion, LayoutQuery layout, Func<ulong> buildId, Func<uint>? memoryVersion = null)
    {
        try
        {
            uint version = abiVersion();
            if (version != ExpectedAbiVersion)
            {
                return new AbiReport(false, $"libfbt has ABI {version} and this plugin needs ABI {ExpectedAbiVersion}");
            }

            uint memory = (memoryVersion ?? NativeMemoryVersion)();
            if (memory != ExpectedMemoryVersion)
            {
                return new AbiReport(false, $"libfbt has memory format {memory} and this plugin needs {ExpectedMemoryVersion}");
            }

            foreach (RecordType type in Enum.GetValues<RecordType>())
            {
                (uint size, uint alignment) = ManagedLayout(type);
                if (layout(type, out uint nativeSize, out uint nativeAlignment) != 0 || nativeSize != size || nativeAlignment != alignment)
                {
                    return new AbiReport(false, $"{type} is {nativeSize} bytes aligned to {nativeAlignment} in libfbt and {size} aligned to {alignment} here");
                }
            }

            _ = CcMath.Exp(0f);

            return new AbiReport(true, $"libfbt ABI {version} memory v{memory} build {buildId():x16}");
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return new AbiReport(false, $"libfbt did not load: {e.Message}");
        }
    }

    internal static (uint Size, uint Alignment) ManagedLayout(RecordType type) => type switch
    {
        RecordType.Observation => LayoutOf<Observation>(),
        RecordType.Command => LayoutOf<Command>(),
        RecordType.FrameHeader => LayoutOf<FrameHeader>(),
        RecordType.EngineConfig => LayoutOf<EngineConfig>(),
        RecordType.BrainConfig => LayoutOf<BrainConfig>(),
        RecordType.Stats => LayoutOf<Stats>(),
        RecordType.PollStatus => LayoutOf<PollStatus>(),
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };

    // A trailing byte pads the struct by exactly the alignment of T.
    private static (uint Size, uint Alignment) LayoutOf<T>() where T : unmanaged
        => ((uint)Unsafe.SizeOf<T>(), (uint)(Unsafe.SizeOf<Padded<T>>() - Unsafe.SizeOf<T>()));

    [StructLayout(LayoutKind.Sequential)]
    private struct Padded<T> where T : unmanaged
    {
        public T Value;
        public byte Tail;
    }

    private static uint NativeLayout(RecordType type, out uint size, out uint alignment) => NativeLayoutOf((uint)type, out size, out alignment);

    [LibraryImport(LibraryName, EntryPoint = "fbt_abi_version")]
    private static partial uint NativeAbiVersion();

    [LibraryImport(LibraryName, EntryPoint = "fbt_memory_version")]
    private static partial uint NativeMemoryVersion();

    [LibraryImport(LibraryName, EntryPoint = "fbt_build_id")]
    private static partial ulong NativeBuildId();

    [LibraryImport(LibraryName, EntryPoint = "fbt_layout")]
    private static partial uint NativeLayoutOf(uint typeId, out uint size, out uint alignment);
}
