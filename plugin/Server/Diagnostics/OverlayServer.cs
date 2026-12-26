using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Networking;
using Barotrauma.Plugins;

namespace FlyBrainTrauma;

public sealed partial class FlyBrainTraumaPlugin
{
    private const int UpdatesPerReading = 3;
    private const int UpdatesPerWatch   = 300;
    private const string NeedsClient    = "Run fbt debug hud on a client with FlyBrainTrauma enabled.";

    private readonly Dictionary<Client, (int Until, WatchRequest Request)> watchers = new();

    private IGameNetwork? network;
    private int update;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void RegisterOverlay(IDebugConsole output)
    {
        output.RegisterCommand(OverlayCommand.Name, OverlayCommand.Help, CommandFlags.None,
            _ => output.NewMessage(NeedsClient),
            static (client, _, _) => GameMain.Server?.SendConsoleMessage(NeedsClient, client));
        network = PluginServiceProvider.GetService<IGameNetwork>();
        network.RegisterNetworkHeaders<OverlayHeader>();
        network.RegisterHandler<OverlayHeader, VersionMessage>(OverlayHeader.Version,
            (_, client) => network?.SendToClient(client, OverlayHeader.Version, VersionMessage.Current));
        network.RegisterHandler<OverlayHeader, WatchRequest>(OverlayHeader.Watch, Watch);
        network.RegisterHandler<OverlayHeader, PayrollMessage>(OverlayHeader.Payroll,
            (_, client) => network?.SendToClient(client, OverlayHeader.Payroll, Payroll.List));
    }

    private void Watch(WatchRequest request, Client client)
    {
        if (request.On)
        {
            watchers[client] = (update + UpdatesPerWatch, request);
        }
        else
        {
            watchers.Remove(client);
        }
    }

    private void PostUpdate(float deltaTime)
    {
        ServerCost.PostUpdate(deltaTime);
        try
        {
            SendReadings();
        }
        catch (Exception e)
        {
            watchers.Clear();
            console?.ThrowError("The fly brain overlay could not send its readings", e);
        }
    }

    private void SendReadings()
    {
        if (++update % UpdatesPerReading != 0 || host is not { } active || watchers.Count == 0 && !active.Feed.Measuring)
        {
            return;
        }

        bool requested = false;
        foreach (var (client, watch) in watchers)
        {
            if (update > watch.Until || GameMain.Server?.ConnectedClients.Contains(client) != true)
            {
                watchers.Remove(client);
                continue;
            }

            requested |= watch.Request.Matrix;
        }

        var image = active.Feed.Matrix(requested);
        foreach (var (client, watch) in watchers)
        {
            try
            {
                foreach (var packet in active.Feed.Population(watch.Request, (uint)update))
                {
                    network?.SendToClient(client, OverlayHeader.Population, packet);
                }

                if (watch.Request.Matrix && image is { } frame)
                {
                    network?.SendToClient(client, OverlayHeader.Matrix, frame);
                }
            }
            catch (Exception e)
            {
                watchers.Remove(client);
                console?.ThrowError("The fly brain overlay could not update a viewer", e);
            }
        }
    }
}
