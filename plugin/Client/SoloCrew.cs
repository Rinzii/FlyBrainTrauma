using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Plugins;

namespace FlyBrainTrauma;

internal sealed class SoloCrew(IDebugConsole console, ComputeSettings settings) : IDisposable
{
    private const int UpdatesPerCheck = 30;

    private readonly BrainRoster roster = new() { Fallback = () => settings.Binding };
    private GameSession? session;
    private bool tracked;
    private bool failed;
    private int update;

    public CrewHost? Host { get; private set; }
    public BrainRoster Roster => roster;

    internal static void UseServerLibrary() => NativeLibrary.SetDllImportResolver(typeof(SoloCrew).Assembly, Resolve);

    private static string Folder => Path.GetDirectoryName(typeof(SoloCrew).Assembly.Location)!;

    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? search)
    {
        if (name != AbiCheck.LibraryName)
        {
            return IntPtr.Zero;
        }

        // Only the server's dependency file lists the native library.
        string server = Path.GetFullPath(Path.Combine(Folder, "../Server/FlyBrainTrauma.dll"));
        return File.Exists(server) && new AssemblyDependencyResolver(server).ResolveUnmanagedDllToPath(name) is { } library ? NativeLibrary.Load(library) : IntPtr.Zero;
    }

    public string Run(string[] args)
    {
        if (Host == null && GameMain.GameSession is not { IsRunning: true })
        {
            return "Start or load a game first.";
        }

        if (GameMain.GameSession?.GameMode?.Preset == GameModePreset.Tutorial)
        {
            return "Fly brains stay out of the tutorial.";
        }

        return Start() ?? Host!.Command.Run(args);
    }

    private string? Start()
    {
        if (Host != null)
        {
            return null;
        }

        try
        {
            AbiReport report = AbiCheck.Run();
            if (!report.Passed)
            {
                throw new InvalidOperationException(report.Message);
            }

            Host = new CrewHost(console, settings, Path.GetFullPath(Path.Combine(Folder, "../../Data/malecns-v1.0.fbg")), roster);
            tracked = true;
            return null;
        }
        catch (Exception e)
        {
            failed = true;
            return $"FlyBrainTrauma could not start the fly brains: {e.Message}";
        }
    }

    public void Update(float deltaTime)
    {
        if (GameMain.NetworkMember != null)
        {
            Dispose();
            return;
        }

        Follow();
        if (Host == null && ++update % UpdatesPerCheck == 0 && !failed && session is { IsRunning: true, GameMode: CampaignMode mode } && Wanted(mode) &&
            Start() is { } problem)
        {
            console.AddWarning(problem);
        }

        Host?.Tune();
        if (!GameMain.Instance.Paused)
        {
            Host?.Update(deltaTime);
        }
    }

    private void Follow()
    {
        if (ReferenceEquals(session, GameMain.GameSession))
        {
            return;
        }

        Dispose();
        session = GameMain.GameSession;
        tracked = failed = false;
    }

    private bool Wanted(CampaignMode mode) => !roster.Blocked(mode) &&
        (roster.Automatic(mode) != BindingMode.Off || mode.CrewManager.GetCharacterInfos().Any(info => roster.Bound(info)));

    public void EndRound() => Host?.Crew.EndRound();

    public void Load(CampaignMode mode, XElement? root)
    {
        if (GameMain.NetworkMember != null)
        {
            return;
        }

        Follow();
        if (root != null)
        {
            Record(mode, root, loading: true);
            tracked = root.Attribute("flybraincampaign") != null || roster.Blocked(mode);
        }
    }

    public void Save(CampaignMode mode, XElement root)
    {
        if (GameMain.NetworkMember == null && tracked)
        {
            Record(mode, root, loading: false);
        }
    }

    private void Record(CampaignMode mode, XElement root, bool loading)
    {
        if (Host != null)
        {
            Host.Crew.Campaign(mode, root, loading);
            return;
        }

        try
        {
            FlyCrew.Record(roster, mode, root, loading);
        }
        catch (Exception error)
        {
            console.AddWarning($"Could not {(loading ? "read" : "save")} the fly brain campaign ({error.Message})");
        }
    }

    public void Dispose()
    {
        var host = Host;
        Host = null;
        host?.Dispose();
    }
}
