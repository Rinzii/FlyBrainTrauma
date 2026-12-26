using System;

namespace FlyBrainTrauma;

internal sealed class CrewPage
{
    private readonly float[][] chunks = new float[CrewStream.PageSize / CrewStream.PerPacket][];
    private uint frame;
    private int first;
    private int count;
    private int total;
    private ushort watched;

    internal void Capture(FlyCrew crew, WatchRequest request, uint update)
    {
        if (frame == update)
        {
            return;
        }

        frame = update;
        watched = crew.Watched?.Bot?.ID ?? 0;
        total = request.Focus ? Math.Min(1, crew.BrainCount) : crew.BrainCount;
        first = CrewStream.Start(request.Page, total);
        count = Math.Clamp(total - first, 1, CrewStream.PageSize);

        for (int offset = 0; offset < count; offset += CrewStream.PerPacket)
        {
            int size = Math.Min(CrewStream.PerPacket, count - offset) * CrewStream.Width;
            int chunk = offset / CrewStream.PerPacket;
            if (chunks[chunk]?.Length != size)
            {
                chunks[chunk] = new float[size];
            }
        }

        var regions = crew.Regions;
        if (total == 0)
        {
            Array.Clear(chunks[0]);
            CrewBrain.ReadRegions(chunks[0], regions);
        }

        int index = 0;
        int written = 0;
        foreach (var brain in crew.Members)
        {
            if (request.Focus ? brain != crew.Watched : index++ < first)
            {
                continue;
            }

            var values = chunks[written / CrewStream.PerPacket].AsSpan(written % CrewStream.PerPacket * CrewStream.Width, CrewStream.Width);
            brain.Read(values, update);
            CrewBrain.ReadRegions(values, regions);
            if (++written == count)
            {
                break;
            }
        }
    }

    internal PopulationMessage Packet(int offset) => new()
    {
        Frame = frame,
        Watched = watched,
        Total = (ushort)total,
        First = (ushort)(first + offset),
        Values = chunks[offset / CrewStream.PerPacket]
    };

    internal int Count => count;
}
