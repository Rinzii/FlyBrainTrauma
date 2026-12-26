using System.Runtime.InteropServices;

namespace FlyBrainTrauma;

internal static partial class CcMath
{
    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_exp")]
    internal static partial float Exp(float value);

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_log")]
    internal static partial float Log(float value);

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_cos")]
    internal static partial float Cos(float value);

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_atan")]
    internal static partial float Atan(float value);

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_sqrt")]
    internal static partial float Sqrt(float value);
}
