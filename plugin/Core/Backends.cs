using System;
using System.Runtime.InteropServices;

namespace FlyBrainTrauma;

internal static partial class Backends
{
    private const int LaunchSetting = 0;
    private const uint CpuOnly = 1u << (int)DeviceReading.Cpu;

    private static readonly Lazy<uint> found = new(Find);

    internal static uint Supported => found.Value;

    internal static bool Offers(uint supported, int backend) => backend switch
    {
        LaunchSetting or (int)DeviceReading.Cpu => true,
        (int)DeviceReading.Auto => (supported & ~CpuOnly) != 0,
        _ => (supported >> backend & 1u) != 0,
    };

    private static uint Find()
    {
        try
        {
            return NativeSupported();
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return CpuOnly;
        }
    }

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_supported_backends")]
    private static partial uint NativeSupported();
}
