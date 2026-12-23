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

namespace FlyBrainTrauma;

public sealed partial class FlyBrainTraumaPlugin : IBarotraumaPlugin
{
    private IDebugConsole? console;
    private ISimpleHookService? hooks;
    private FlyCrew? crew;
    private ComputeSettings? settings;
    private ComputeOptions applied;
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
            settings = new ComputeSettings(PluginServiceProvider.GetService<ISettingsService>(),
                (_, client) => client != null && GameMain.Server?.OwnerConnection is { } owner && client.Connection == owner,
                message => output.AddWarning(message));
            applied = Options(settings);
            crew = new FlyCrew(GraphPath(), message => output.NewMessage(message), applied);
            AssemblyLoadContext.GetLoadContext(GetType().Assembly)!.Unloading += Unload;

            var command = new FlyBrainCommand(crew);
            output.RegisterCommand(FlyBrainCommand.Name, FlyBrainCommand.Help, CommandFlags.None,
                args => output.NewMessage(command.Run(args)),
                (client, _, args) =>
                {
                    if (GameMain.Server is not { } server)
                    {
                        return;
                    }

                    bool host = client.Connection == server.OwnerConnection;
                    bool admin = CanCalibrate(client);
                    bool wasBusy = crew.Calibration.Busy;
                    string reply = command.Run(args, host, admin);
                    if (!wasBusy && crew.Calibration.Busy && (host || admin))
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
            AppDomain.CurrentDomain.SetData(ReadoutSource.Slot, (Func<float[]?>)crew.Read);
        }
        catch (Exception e)
        {
            Dispose();
            output.AddWarning($"FlyBrainTrauma is disabled: {e.Message}");
        }
    }

    public void OnContentLoaded()
    {
    }

    private void Unload(AssemblyLoadContext context)
    {
        context.Unloading -= Unload;
        try
        {
            Interlocked.Exchange(ref matrix, null)?.Dispose();
        }
        finally
        {
            Interlocked.Exchange(ref crew, null)?.Dispose();
        }
    }

    public void Dispose()
    {
        AppDomain.CurrentDomain.SetData(ReadoutSource.Slot, null);
        hooks?.DeregisterHook<PluginOnPreUpdateDelegate>(Update);
        hooks?.DeregisterHook<PluginOnPostUpdateDelegate>(PostUpdate);
        hooks?.DeregisterHook<PluginRoundEndedDelegate>(EndRound);
        hooks?.DeregisterHook<PluginCampaignLoadDelegate>(LoadCampaign);
        hooks?.DeregisterHook<PluginCampaignSaveDelegate>(SaveCampaign);
        hooks = null;
        console?.DeregisterCommand(FlyBrainCommand.Name);
        console?.DeregisterCommand(OverlayCommand.Name);
        watchers.Clear();
        network = null;

        Unload(AssemblyLoadContext.GetLoadContext(GetType().Assembly)!);
    }

    private static ComputeOptions Options(ComputeSettings settings)
        => new((uint)settings.Backend.Value, (uint)settings.Workers.Value, (uint)settings.Threads.Value, (uint)settings.Reserve.Value);

    private static bool CanCalibrate(Client client)
        => client.HasPermission(ClientPermissions.ManageSettings) && client.HasPermission(ClientPermissions.ConsoleCommands);

    private void Update(float deltaTime)
    {
        if (crew != null && crew.Calibration.Tick(crew.BrainCount) is { } message)
        {
            console?.NewMessage(message);
            if (observer is { } client && GameMain.Server is { } server && server.ConnectedClients.Contains(client) &&
                (client.Connection == server.OwnerConnection || CanCalibrate(client)))
            {
                foreach (string line in ConsoleReply.Lines(message))
                {
                    server.SendConsoleMessage(line, client);
                }
            }

            if (!crew.Calibration.Busy) observer = null;
        }

        if (crew != null && !crew.Calibration.Busy && settings != null && Options(settings) != applied)
        {
            applied = Options(settings);
            try
            {
                crew.Configure(applied);
                settings.Save();
            }
            catch (Exception exception)
            {
                console?.AddWarning($"FlyBrainTrauma could not apply or save settings: {exception.Message}");
            }
        }

        try
        {
            crew?.Update(deltaTime);
        }
        catch (Exception e)
        {
            crew?.EndRound();
            crew?.SetAutomatic(BindingMode.Off);
            console?.AddWarning($"FlyBrainTrauma released the crew: {e.Message}");
        }
    }

    private void EndRound(GameSession session) => crew?.EndRound();

    private void LoadCampaign(CampaignMode mode, Option<XElement> element, CampaignSettings settings)
    {
        if (element.TryUnwrap(out XElement? root))
        {
            crew?.Campaign(mode, root, true);
        }
    }

    private void SaveCampaign(CampaignMode mode, XElement root) => crew?.Campaign(mode, root, false);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IDebugConsole FetchConsole() => PluginServiceProvider.GetService<IDebugConsole>();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ISimpleHookService FetchHooks() => PluginServiceProvider.GetService<ISimpleHookService>();

    private static string GraphPath()
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof(FlyBrainTraumaPlugin).Assembly.Location)!, "../../Data/malecns-v1.0.fbg"));

    private static string LibraryPath()
        => new AssemblyDependencyResolver(typeof(FlyBrainTraumaPlugin).Assembly.Location).ResolveUnmanagedDllToPath(AbiCheck.LibraryName) ?? "an unresolved path";
}
