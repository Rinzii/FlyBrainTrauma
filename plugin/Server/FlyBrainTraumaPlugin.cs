using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Networking;
using Barotrauma.Plugins;
using HarmonyLib;

namespace FlyBrainTrauma;

public sealed partial class FlyBrainTraumaPlugin : IBarotraumaPlugin
{
    private IDebugConsole? console;
    private ISimpleHookService? hooks;
    private CrewHost? host;
    private Client? observer;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Init()
    {
        IDebugConsole output;
        try
        {
            output  = FetchConsole();
            console = output;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"FlyBrainTrauma has no debug console and stays disabled: {e.Message}");

            return;
        }

        try
        {
            AbiReport report = AbiCheck.Run();
            if (!report.Passed)
            {
                output.AddWarning($"FlyBrainTrauma is disabled: {report.Message}");

                return;
            }

            output.NewMessage($"FlyBrainTrauma: {report.Message} from {LibraryPath()}");
            var settings = new ComputeSettings(PluginServiceProvider.GetService<ISettingsService>(),
                (_, client) => client != null && GameMain.Server?.OwnerConnection is { } owner && client.Connection == owner,
                message => output.AddWarning(message));
            settings.Announce();
            var roster = new BrainRoster { Fallback = () => settings.Binding };
            var opened = host = new CrewHost(output, settings, GraphPath(), roster);
            AssemblyLoadContext.GetLoadContext(GetType().Assembly)!.Unloading += Unload;

            output.RegisterCommand(FlyBrainCommand.Name, FlyBrainCommand.Help, CommandFlags.None,
                args => output.NewMessage(opened.Command.Run(args)),
                (client, _, args) =>
                {
                    if (GameMain.Server is not { } server)
                    {
                        return;
                    }

                    bool owner = client.Connection == server.OwnerConnection;
                    bool admin = CanCalibrate(client);
                    bool wasBusy = opened.Crew.Calibration.Busy;
                    string reply = opened.Command.Run(args, owner, admin);
                    if (!wasBusy && opened.Crew.Calibration.Busy && (owner || admin))
                    {
                        observer = client;
                    }

                    foreach (string line in ConsoleReply.Lines(reply))
                    {
                        server.SendConsoleMessage(line, client);
                    }
                });
            RegisterOverlay(output);
            hooks = FetchHooks();
            hooks.RegisterHook<PluginOnPreUpdateDelegate>(Update);
            hooks.RegisterHook<PluginOnPostUpdateDelegate>(PostUpdate);
            hooks.RegisterHook<PluginRoundEndedDelegate>(EndRound);
            hooks.RegisterHook<PluginCampaignLoadDelegate>(LoadCampaign);
            hooks.RegisterHook<PluginCampaignSaveDelegate>(SaveCampaign);
            FlyWallets.Open(roster);
            hooks.RegisterHook<PluginOnCharacterCreated>(FlyWallets.Return);
            OpenPayroll(output);
            AppDomain.CurrentDomain.SetData(ReadoutSource.Slot, (Func<float[]?>)opened.Crew.Read);
        }
        catch (Exception e)
        {
            Dispose();
            output.AddWarning($"FlyBrainTrauma is disabled: {e.Message}");
        }
    }

    private static void OpenPayroll(IDebugConsole output)
    {
        Patch(output, "Fly crew cannot earn mission pay", Payroll.Open);
        Patch(output, "The talent menu can spend more points than a fly has", TalentGuard.Open);
    }

    private static void Patch(IDebugConsole output, string loss, Action<Harmony> open)
    {
        try
        {
            open(FetchHarmony());
        }
        catch (Exception e)
        {
            output.AddWarning($"{loss}: {e.GetBaseException().Message}");
        }
    }

    public void OnContentLoaded()
    {
    }

    private void Unload(AssemblyLoadContext context)
    {
        context.Unloading -= Unload;
        Interlocked.Exchange(ref host, null)?.Dispose();
    }

    public void Dispose()
    {
        AppDomain.CurrentDomain.SetData(ReadoutSource.Slot, null);
        hooks?.DeregisterHook<PluginOnPreUpdateDelegate>(Update);
        hooks?.DeregisterHook<PluginOnPostUpdateDelegate>(PostUpdate);
        hooks?.DeregisterHook<PluginRoundEndedDelegate>(EndRound);
        hooks?.DeregisterHook<PluginCampaignLoadDelegate>(LoadCampaign);
        hooks?.DeregisterHook<PluginCampaignSaveDelegate>(SaveCampaign);
        hooks?.DeregisterHook<PluginOnCharacterCreated>(FlyWallets.Return);
        hooks = null;
        console?.DeregisterCommand(FlyBrainCommand.Name);
        console?.DeregisterCommand(OverlayCommand.Name);
        watchers.Clear();
        network = null;

        Unload(AssemblyLoadContext.GetLoadContext(GetType().Assembly)!);
    }

    private static bool CanCalibrate(Client client)
        => client.HasPermission(ClientPermissions.ManageSettings) && client.HasPermission(ClientPermissions.ConsoleCommands);

    private void Update(float deltaTime)
    {
        if (host is not { } active)
        {
            return;
        }

        if (active.Tune() is { } message)
        {
            if (observer is { } client && GameMain.Server is { } server && server.ConnectedClients.Contains(client) &&
                (client.Connection == server.OwnerConnection || CanCalibrate(client)))
            {
                foreach (string line in ConsoleReply.Lines(message))
                {
                    server.SendConsoleMessage(line, client);
                }
            }

            if (!active.Crew.Calibration.Busy) observer = null;
        }

        active.Update(deltaTime);
    }

    private void EndRound(GameSession session) => host?.Crew.EndRound();

    private void LoadCampaign(CampaignMode mode, Option<XElement> element, CampaignSettings settings)
    {
        if (element.TryUnwrap(out XElement? root))
        {
            host?.Crew.Campaign(mode, root, true);
        }
    }

    private void SaveCampaign(CampaignMode mode, XElement root) => host?.Crew.Campaign(mode, root, false);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IDebugConsole FetchConsole() => PluginServiceProvider.GetService<IDebugConsole>();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ISimpleHookService FetchHooks() => PluginServiceProvider.GetService<ISimpleHookService>();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Harmony FetchHarmony() => PluginServiceProvider.GetService<IHarmonyProvider>().GetHarmony();

    private static string GraphPath()
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof(FlyBrainTraumaPlugin).Assembly.Location)!, "../../Data/malecns-v1.0.fbg"));

    private static string LibraryPath()
        => new AssemblyDependencyResolver(typeof(FlyBrainTraumaPlugin).Assembly.Location).ResolveUnmanagedDllToPath(AbiCheck.LibraryName) ?? "an unresolved path";
}
