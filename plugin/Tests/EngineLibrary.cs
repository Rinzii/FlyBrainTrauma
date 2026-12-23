using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace FlyBrainTrauma.Tests;

internal static class EngineLibrary
{
    public static string Path =>
        Environment.GetEnvironmentVariable("FBT_LIBRARY") ?? throw new InvalidOperationException("Set FBT_LIBRARY to the engine library built for this process's architecture.");

    [ModuleInitializer]
    internal static void ResolveFromEnvironment()
    {
        NativeLibrary.SetDllImportResolver(typeof(AbiCheck).Assembly, static (name, _, _) => name == AbiCheck.LibraryName ? NativeLibrary.Load(Path) : IntPtr.Zero);
    }
}
