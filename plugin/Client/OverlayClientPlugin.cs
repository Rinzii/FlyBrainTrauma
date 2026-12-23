using System;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Plugins;
using Microsoft.Xna.Framework.Graphics;

namespace FlyBrainTrauma;

public sealed class OverlayClientPlugin : IBarotraumaPlugin
{
    private const int SilentAsks   = 3;

    private readonly CrewViews crew = new();
    private BrainView View => crew[0];
    private ushort page;

    private IDebugConsole? console;
    private IGameNetwork? network;
    private ISimpleHookService? hooks;
    private readonly MatrixPanel matrix = new();
    private HudMode display = HudMode.Detailed;
    private bool isOn;
    private int unanswered;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Init()
    {
        console = PluginServiceProvider.GetService<IDebugConsole>();
        _ = new ComputeSettings(PluginServiceProvider.GetService<ISettingsService>(),
            (_, _) => GameMain.Client is null || GameMain.Client.IsServerOwner, message => console.AddWarning(message));

        network = PluginServiceProvider.GetService<IGameNetwork>();
        network.RegisterNetworkHeaders<OverlayHeader>();
        network.RegisterHandler<OverlayHeader, ReadingMessage>(OverlayHeader.Reading, Receive);
        network.RegisterHandler<OverlayHeader, PopulationMessage>(OverlayHeader.Population, ReceivePopulation);
        network.RegisterHandler<OverlayHeader, MatrixMessage>(OverlayHeader.Matrix, ReceiveMatrix);
        console.RegisterCommand(ClientCommand.Name, OverlayCommand.Help, CommandFlags.DoNotRelayToServer, Run);
        console.RegisterCommand(OverlayCommand.Name, OverlayCommand.Help, CommandFlags.DoNotRelayToServer, _ => Toggle());
        hooks = PluginServiceProvider.GetService<ISimpleHookService>();
        hooks.RegisterHook<PluginOnPostUpdateDelegate>(Update);
        hooks.RegisterHook<PluginGameModeDrawDelegate>(Draw);
    }

    public void OnContentLoaded()
    {
    }

    public void Dispose()
    {
        hooks?.DeregisterHook<PluginOnPostUpdateDelegate>(Update);
        hooks?.DeregisterHook<PluginGameModeDrawDelegate>(Draw);
        hooks = null;
        console?.DeregisterCommand(ClientCommand.Name);
        console?.DeregisterCommand(OverlayCommand.Name);
        isOn = false;
    }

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
        else
        {
            console?.NewMessage("Join or host a game to use server commands. Use fbt debug hud to toggle the overlay.");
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
        unanswered = 0;
        console?.NewMessage(GameMain.Client is null ? "The fly brain overlay is on and waiting for a server" : "The fly brain overlay is on");
    }

    private void TurnOff(string message)
    {
        isOn = false;
        crew.Forget();
        matrix.Clear();

        if (GameMain.Client is not null)
        {
            network?.Send(OverlayHeader.Watch, new WatchRequest { On = false });
        }

        console?.NewMessage(message);
    }

    private void Receive(ReadingMessage message)
    {
        unanswered = 0;
        if (isOn)
        {
            crew.Legacy(message.Values);
            matrix.Track(View);
        }
    }

    private void ReceivePopulation(PopulationMessage message)
    {
        if (isOn && display != HudMode.Matrix && crew.Receive(message.Frame, message.First, message.Total, message.Watched, message.Values))
        {
            unanswered = 0;
            page = (ushort)crew.Page;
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
        if (display == HudMode.Matrix || unanswered == SilentAsks)
        {
            network?.Send(OverlayHeader.Watch, new WatchRequest { On = true, Details = true, Matrix = display == HudMode.Matrix, Regions = true });
        }
        else
        {
            network?.Send(OverlayHeader.Inspect, new InspectRequest { Page = page, Focus = display == HudMode.Focus });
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
