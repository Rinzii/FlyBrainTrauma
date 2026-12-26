using System;
using System.Collections.Generic;
using System.Threading;

namespace FlyBrainTrauma;

internal sealed class OverlayFeed(FlyCrew crew) : IDisposable
{
    private readonly Dictionary<int, CrewPage> pages = new();
    private ActivityMatrix? matrix;

    public bool Measuring => matrix != null;

    public IEnumerable<PopulationMessage> Population(WatchRequest request, uint frame)
    {
        int key = request.Focus ? -1 : CrewStream.Start(request.Page, crew.BrainCount);
        if (!pages.TryGetValue(key, out var page))
        {
            pages[key] = page = new CrewPage();
        }

        page.Capture(crew, request, frame);
        for (int offset = 0; offset < page.Count; offset += CrewStream.PerPacket)
        {
            yield return page.Packet(offset);
        }
    }

    public MatrixMessage? Matrix(bool requested)
    {
        if (!requested || crew.Watched is not { } source)
        {
            matrix?.Poll(null, 0, 0);
            if (matrix is { Idle: true })
            {
                matrix = null;
            }

            return null;
        }

        matrix ??= new ActivityMatrix();
        var frame = matrix.Poll(source.Slot, source.Epoch, crew.Device.Backend);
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

    public void Dispose() => Interlocked.Exchange(ref matrix, null)?.Dispose();
}
