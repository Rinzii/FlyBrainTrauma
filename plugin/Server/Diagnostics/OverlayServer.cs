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

    private readonly Dictionary<Client, (int Until, WatchRequest Request, InspectRequest? Inspect)> watchers = new();
    private readonly Dictionary<int, CrewPage> pages = new();

    private IGameNetwork? network;
    private ActivityMatrix? matrix;
    private int update;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void RegisterOverlay(IDebugConsole output)
    {
        output.RegisterCommand(OverlayCommand.Name, OverlayCommand.Help, CommandFlags.None,
            _ => output.NewMessage(NeedsClient),
            static (client, _, _) => GameMain.Server?.SendConsoleMessage(NeedsClient, client));
        network = PluginServiceProvider.GetService<IGameNetwork>();
        network.RegisterNetworkHeaders<OverlayHeader>();
        network.RegisterHandler<OverlayHeader, WatchRequest>(OverlayHeader.Watch, Watch);
        network.RegisterHandler<OverlayHeader, InspectRequest>(OverlayHeader.Inspect, Inspect);
    }

    private void Inspect(InspectRequest request, Client client)
    {
        watchers[client] = (update + UpdatesPerWatch, default, request);
    }

    private void Watch(WatchRequest request, Client client)
    {
        if (request.On)
        {
            watchers[client] = (update + UpdatesPerWatch, request, null);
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
        if (++update % UpdatesPerReading != 0 || watchers.Count == 0 && matrix == null)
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

        var image = ReadMatrix(requested ? crew?.Watched : null);
        if (watchers.Count == 0)
        {
            return;
        }

        float[]? snapshot = null;
        float[]? legacy = null;
        float[]? detailed = null;

        foreach (var (client, watch) in watchers)
        {
            try
            {
                if (watch.Inspect is { } inspection && crew is { BrainCount: > 0 })
                {
                    SendPage(client, inspection, crew);
                    continue;
                }

                var values = snapshot ??= crew?.Read() ?? [];
                var reading = watch.Inspect.HasValue || watch.Request.Regions ? values : watch.Request.Details
                    ? detailed ??= ReadoutSource.Legacy(values, details: true)
                    : legacy ??= ReadoutSource.Legacy(values);
                network?.SendToClient(client, OverlayHeader.Reading, new ReadingMessage { Values = reading });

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

    private void SendPage(Client client, InspectRequest request, FlyCrew active)
    {
        int key = request.Focus ? -1 : CrewStream.Start(request.Page, active.BrainCount);
        if (!pages.TryGetValue(key, out var page))
        {
            pages[key] = page = new CrewPage();
        }

        page.Capture(active, request, (uint)update);
        for (int offset = 0; offset < page.Count; offset += CrewStream.PerPacket)
        {
            network?.SendToClient(client, OverlayHeader.Population, page.Packet(offset));
        }
    }

    private MatrixMessage? ReadMatrix(CrewBrain? source)
    {
        if (source == null)
        {
            matrix?.Poll(null, 0, 0);
            if (matrix is { Idle: true })
            {
                matrix = null;
            }

            return null;
        }

        matrix ??= new ActivityMatrix();
        var frame = matrix.Poll(source.Slot, source.Epoch, crew!.Device.Backend);
        if (frame == null || source.Bot == null)
        {
            return null;
        }

        return new MatrixMessage
        {
            Bot = source.Bot.ID,
            Epoch = source.Epoch,
            Start = frame.Start,
            End = frame.End,
            Missed = frame.Missed,
            Backend = frame.Backend,
            Milliseconds = frame.Milliseconds,
            Varying = frame.Varying,
            MeanAbsolute = frame.MeanAbsolute,
            BodyIds = frame.BodyIds,
            Indices = frame.Indices,
            Rates = frame.Rates,
            Coefficients = frame.Coefficients
        };
    }
}
