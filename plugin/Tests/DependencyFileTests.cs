using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class DependencyFileTests
{
    private sealed class ComponentContext : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver resolver;
        private readonly string mainAssemblyDir;
        private readonly string resolvedMainAssemblyDir;

        public ComponentContext(string mainAssemblyPath) : base(isCollectible: true)
        {
            resolver                = new AssemblyDependencyResolver(mainAssemblyPath);
            mainAssemblyDir         = Path.GetDirectoryName(mainAssemblyPath)!;
            string? resolvedMain    = resolver.ResolveAssemblyToPath(AssemblyName.GetAssemblyName(mainAssemblyPath));
            resolvedMainAssemblyDir = Path.GetDirectoryName(resolvedMain ?? mainAssemblyPath)!;
        }

        public string? LoadedLibraryPath { get; private set; }

        private string ToComponentPath(string resolvedPath)
            => Path.GetFullPath(Path.Combine(mainAssemblyDir, Path.GetRelativePath(resolvedMainAssemblyDir, resolvedPath)));

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            string? path = resolver.ResolveAssemblyToPath(assemblyName);

            return path == null ? null : LoadFromAssemblyPath(ToComponentPath(path));
        }

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            string? path = resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            if (path == null)
            {
                return IntPtr.Zero;
            }

            LoadedLibraryPath = ToComponentPath(path);

            return LoadUnmanagedDllFromPath(LoadedLibraryPath);
        }
    }

    [Fact]
    public void LoadsTheEngineThroughTheDependencyFile()
    {
        string rid       = RuntimeInformation.RuntimeIdentifier;
        string component = Directory.CreateTempSubdirectory("fbt-component-").FullName;
        try
        {
            string mainPath = BuildComponent(component, rid);
            var context     = new ComponentContext(mainPath);
            (bool passed, string message) = RunIsolatedCheck(context, mainPath);
            Assert.True(passed, message);
            Assert.Equal(Path.Combine(component, "runtimes", rid, "native", Path.GetFileName(EngineLibrary.Path)), context.LoadedLibraryPath);
        }
        finally
        {
            Directory.Delete(component, recursive: true);
        }
    }

    [Fact]
    [Trait("Process", "Fresh")]
    public void DoesNotFallBackToTheAssemblyFolder()
    {
        string component = Directory.CreateTempSubdirectory("fbt-component-").FullName;
        try
        {
            string mainPath = BuildComponent(component, "no-such-rid");
            File.Copy(EngineLibrary.Path, Path.Combine(component, Path.GetFileName(EngineLibrary.Path)));
            var context = new ComponentContext(mainPath);
            (bool passed, string message) = RunIsolatedCheck(context, mainPath);
            Assert.False(passed, "the engine loaded from beside the assembly");
            Assert.Contains("did not load", message);
            Assert.Null(context.LoadedLibraryPath);
        }
        finally
        {
            Directory.Delete(component, recursive: true);
        }
    }

    private static string BuildComponent(string component, string assetRid)
    {
        string core     = typeof(AbiCheck).Assembly.Location;
        string mainPath = Path.Combine(component, Path.GetFileName(core));
        File.Copy(core, mainPath);
        string nativeDir = Path.Combine(component, "runtimes", assetRid, "native");
        Directory.CreateDirectory(nativeDir);
        File.Copy(EngineLibrary.Path, Path.Combine(nativeDir, Path.GetFileName(EngineLibrary.Path)));
        File.WriteAllText(Path.ChangeExtension(mainPath, ".deps.json"), DependencyFile(assetRid, Path.GetFileName(EngineLibrary.Path)));

        return mainPath;
    }

    private static (bool Passed, string Message) RunIsolatedCheck(AssemblyLoadContext context, string mainPath)
    {
        Assembly isolated = context.LoadFromAssemblyPath(mainPath);
        object report     = isolated.GetType(typeof(AbiCheck).FullName!)!.GetMethod(nameof(AbiCheck.Run), Type.EmptyTypes)!.Invoke(null, null)!;
        Type reportType   = report.GetType();

        return ((bool)reportType.GetProperty(nameof(AbiReport.Passed))!.GetValue(report)!, (string)reportType.GetProperty(nameof(AbiReport.Message))!.GetValue(report)!);
    }

    private static string DependencyFile(string rid, string libraryFile) => $$"""
        {
          "runtimeTarget": { "name": ".NETCoreApp,Version=v8.0", "signature": "" },
          "compilationOptions": {},
          "targets": {
            ".NETCoreApp,Version=v8.0": {
              "FlyBrainTrauma.Core/0.1.0": {
                "runtime": { "FlyBrainTrauma.Core.dll": {} },
                "runtimeTargets": {
                  "runtimes/{{rid}}/native/{{libraryFile}}": { "rid": "{{rid}}", "assetType": "native" }
                }
              }
            }
          },
          "libraries": {
            "FlyBrainTrauma.Core/0.1.0": { "type": "project", "serviceable": false, "sha512": "" }
          }
        }
        """;
}
