using System;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Plugins;
using HarmonyLib;
using Microsoft.Xna.Framework.Graphics;

namespace FlyBrainTrauma;

public sealed class OverlayClientPlugin : IBarotraumaPlugin
{
    private const int SilentAsks   = 3;
    private const int UpdatesPerReading = 6;

    private readonly CrewViews crew = new();
    private BrainView View => crew[0];
    private WatchRequest Request => new() { On = isOn, Matrix = display == HudMode.Matrix, Focus = display is HudMode.Matrix or HudMode.Focus, Page = page };
    private ushort page;

    private IDebugConsole? console;
    private IGameNetwork? network;
    private ISimpleHookService? hooks;
    private readonly MatrixPanel matrix = new();
    private HudMode display = HudMode.Detailed;
    private bool isOn;
    private bool agreed;
    private int unanswered;
    private SoloCrew? solo;
    private uint update;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Init()
    {
        console = PluginServiceProvider.GetService<IDebugConsole>();
        SoloCrew.UseServerLibrary();
        var registry = PluginServiceProvider.GetService<ISettingsService>();
        var settings = new ComputeSettings(registry, (_, _) => GameMain.Client is null || GameMain.Client.IsServerOwner, message => console.AddWarning(message));
        registry.RegisterSetting(new CreditSetting());
        solo = new SoloCrew(console, settings);
        FlyWallets.Open(solo.Roster);
        AssemblyLoadContext.GetLoadContext(GetType().Assembly)!.Unloading += Unload;

        network = PluginServiceProvider.GetService<IGameNetwork>();
        network.RegisterNetworkHeaders<OverlayHeader>();
        network.RegisterHandler<OverlayHeader, VersionMessage>(OverlayHeader.Version, Agree);
        network.RegisterHandler<OverlayHeader, PopulationMessage>(OverlayHeader.Population, Receive);
        network.RegisterHandler<OverlayHeader, MatrixMessage>(OverlayHeader.Matrix, ReceiveMatrix);
        network.RegisterHandler<OverlayHeader, PayrollMessage>(OverlayHeader.Payroll, CrewPay.Receive);
        console.RegisterCommand(ClientCommand.Name, OverlayCommand.Help, CommandFlags.DoNotRelayToServer, Run);
        console.RegisterCommand(OverlayCommand.Name, OverlayCommand.Help, CommandFlags.DoNotRelayToServer, _ => Toggle());
        hooks = PluginServiceProvider.GetService<ISimpleHookService>();
        hooks.RegisterHook<PluginOnPreUpdateDelegate>(Think);
        hooks.RegisterHook<PluginRoundEndedDelegate>(EndRound);
        hooks.RegisterHook<PluginCampaignLoadDelegate>(LoadCampaign);
        hooks.RegisterHook<PluginCampaignSaveDelegate>(SaveCampaign);
        hooks.RegisterHook<PluginOnPostUpdateDelegate>(Update);
        hooks.RegisterHook<PluginGameModeDrawDelegate>(Draw);
        hooks.RegisterHook<PluginOnCharacterCreated>(FlyWallets.Return);
        OpenCrewPay(console);
    }

    private static void OpenCrewPay(IDebugConsole output)
    {
        Patch(output, "The crew screen cannot show what flies earn", CrewPay.Open);
        Patch(output, "Fly crew cannot earn mission pay in single player", SoloPay.Open);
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

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Harmony FetchHarmony() => PluginServiceProvider.GetService<IHarmonyProvider>().GetHarmony();

    public void OnContentLoaded()
    {
    }

    public void Dispose()
    {
        hooks?.DeregisterHook<PluginOnPreUpdateDelegate>(Think);
        hooks?.DeregisterHook<PluginRoundEndedDelegate>(EndRound);
        hooks?.DeregisterHook<PluginCampaignLoadDelegate>(LoadCampaign);
        hooks?.DeregisterHook<PluginCampaignSaveDelegate>(SaveCampaign);
        hooks?.DeregisterHook<PluginOnPostUpdateDelegate>(Update);
        hooks?.DeregisterHook<PluginGameModeDrawDelegate>(Draw);
        hooks?.DeregisterHook<PluginOnCharacterCreated>(FlyWallets.Return);
        hooks = null;
        console?.DeregisterCommand(ClientCommand.Name);
        console?.DeregisterCommand(OverlayCommand.Name);
        isOn = false;
        Unload(AssemblyLoadContext.GetLoadContext(GetType().Assembly)!);
    }

    private void Unload(AssemblyLoadContext context)
    {
        context.Unloading -= Unload;
        Interlocked.Exchange(ref solo, null)?.Dispose();
    }

    private void Think(float deltaTime)
    {
        solo?.Update(deltaTime);
        if (CrewPay.Asks())
        {
            network?.Send(OverlayHeader.Payroll, new PayrollMessage { Flies = [] });
        }
    }

    private void EndRound(GameSession session)
    {
        CrewPay.Forget();
        solo?.EndRound();
    }

    private void LoadCampaign(CampaignMode mode, Option<XElement> element, CampaignSettings settings)
        => solo?.Load(mode, element.TryUnwrap(out XElement? root) ? root : null);

    private void SaveCampaign(CampaignMode mode, XElement root) => solo?.Save(mode, root);

    private void Run(string[] args)
    {
        if (ClientCommand.Hud(args) is { } mode)
        {
            Toggle(mode);
        }
        else if (GameMain.Client is { } client)
        {
            client.SendConsoleCommand(ClientCommand.Relay(args));
        }
        else if (solo != null)
        {
            foreach (string line in ConsoleReply.Lines(solo.Run(args)))
            {
                console?.NewMessage(line);
            }
        }
    }

    private void Toggle(HudMode mode = HudMode.Toggle)
    {
        if (mode == HudMode.Off || mode == HudMode.Toggle && isOn)
        {
            TurnOff("The fly brain overlay is off");

            return;
        }

        if (mode is HudMode.Next or HudMode.Previous)
        {
            int direction = mode == HudMode.Next ? 1 : -1;
            page = (ushort)((crew.Page + crew.Pages + direction) % crew.Pages);
            if (display != HudMode.Compact)
            {
                display = HudMode.Detailed;
            }
        }
        else
        {
            page = 0;
            display = mode == HudMode.Toggle ? HudMode.Detailed : mode;
        }

        crew.Forget();
        matrix.Clear();
        isOn       = true;
        agreed     = false;
        unanswered = 0;
        console?.NewMessage(GameMain.Client is null && solo?.Host is null ? "The fly brain overlay is on and waiting for a fly crew" : "The fly brain overlay is on");
    }

    private void TurnOff(string message)
    {
        isOn = false;
        crew.Forget();
        matrix.Clear();

        if (agreed && GameMain.Client is not null)
        {
            network?.Send(OverlayHeader.Watch, Request);
        }

        agreed = false;

        console?.NewMessage(message);
    }

    private void Agree(VersionMessage server)
    {
        if (!isOn || agreed)
        {
            return;
        }

        if (OverlayFormat.Mismatch(server.Format, server.Version) is { } warning)
        {
            TurnOff(warning);
            return;
        }

        agreed = true;
        unanswered = 0;
        network?.Send(OverlayHeader.Watch, Request);
    }

    private void Receive(PopulationMessage message)
    {
        if (isOn && crew.Receive(message.Frame, message.First, message.Total, message.Watched, message.Values))
        {
            unanswered = 0;
            page = (ushort)crew.Page;
            matrix.Track(View);
        }
    }

    private void ReceiveMatrix(MatrixMessage message)
    {
        if (isOn && display == HudMode.Matrix)
        {
            matrix.Receive(View, message);
        }
    }

    private void Update(float deltaTime)
    {
        if (solo?.Host is { } host)
        {
            Read(host, deltaTime);
            return;
        }

        if (!isOn)
        {
            return;
        }

        if (GameMain.Client is null)
        {
            if (View.HasServer || unanswered != 0)
            {
                crew.Forget();
                matrix.Clear();
                unanswered = 0;
            }

            agreed = false;
            return;
        }

        crew.Advance(deltaTime);
        matrix.Track(View);

        if (!View.RenewWatch())
        {
            return;
        }

        if (!View.HasServer && unanswered >= SilentAsks)
        {
            TurnOff("The fly brain overlay is off: this server does not have it");

            return;
        }

        ++unanswered;
        if (agreed)
        {
            network?.Send(OverlayHeader.Watch, Request);
        }
        else
        {
            network?.Send(OverlayHeader.Version, VersionMessage.Current);
        }
    }

    private void Read(CrewHost host, float deltaTime)
    {
        if (isOn)
        {
            crew.Advance(deltaTime);
            matrix.Track(View);
        }

        if (++update % UpdatesPerReading != 0 || !isOn && !host.Feed.Measuring)
        {
            return;
        }

        if (isOn)
        {
            foreach (var packet in host.Feed.Population(Request, update))
            {
                Receive(packet);
            }
        }

        if (host.Feed.Matrix(isOn && display == HudMode.Matrix) is { } image)
        {
            ReceiveMatrix(image);
        }
    }

    private void Draw(GameMode mode, SpriteBatch batch)
    {
        if (!isOn || GUI.DisableHUD)
        {
            return;
        }

        try
        {
            if (display == HudMode.Matrix)
            {
                matrix.Draw(batch, View);
            }
            else
            {
                BrainPanel.Draw(batch, crew, display);
            }
        }
        catch (Exception e)
        {
            TurnOff("The fly brain overlay is off because drawing failed");
            console?.ThrowError("The fly brain overlay could not draw", e);
        }
    }
}
