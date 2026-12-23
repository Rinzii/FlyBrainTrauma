using System;

namespace FlyBrainTrauma;

internal sealed class CrewViews
{
    private readonly BrainView[] views = new BrainView[2 * CrewStream.PageSize];
    private float silence;
    private int saved;
    private uint newest;
    private int received;

    public CrewViews()
    {
        for (int i = 0; i < views.Length; ++i)
        {
            views[i] = new BrainView();
        }
    }

    public BrainView this[int index] => views[index];
    public int Count { get; private set; }
    public int Total { get; private set; }
    public int Page { get; private set; }
    public int Pages => Math.Max(1, (Total + CrewStream.PageSize - 1) / CrewStream.PageSize);
    public ushort Watched { get; private set; }

    public void Advance(float deltaTime)
    {
        silence += deltaTime;

        for (int i = 0; i < Math.Max(Count, 1); ++i)
        {
            views[i].Advance(deltaTime);
        }
    }

    public void Forget()
    {
        foreach (var view in views)
        {
            view.Forget();
        }

        Total = Count = Page = received = 0;
        Watched = 0;
        newest = 0;
        silence = 0;
        saved = 0;
    }

    public void Legacy(float[] values)
    {
        if (received != 0)
        {
            Forget();
        }

        views[0].Receive(values);
        Count = Total = views[0].HasBot ? 1 : 0;
        Watched = views[0].Bot;
    }

    public bool Receive(uint frame, int first, int total, ushort watched, ReadOnlySpan<float> values)
    {
        int rows = Math.Min(total - first, CrewStream.PerPacket);

        if (first < 0 || first % CrewStream.PerPacket != 0 || rows <= 0 || values.Length != rows * CrewStream.Width)
        {
            return false;
        }

        int offset = first % CrewStream.PageSize;
        int page = first / CrewStream.PageSize;
        int bit = 1 << (offset / CrewStream.PerPacket);
        bool same = received != 0 && frame == newest;

        if (received != 0 && (int)(frame - newest) < 0 && silence < 1f)
        {
            return false;
        }

        if (same && ((received & bit) != 0 || total != Total || page != Page || watched != Watched))
        {
            return false;
        }

        for (int i = 0; i < rows; ++i)
        {
            float bot = values[i * CrewStream.Width + (int)Readout.Bot];

            if (bot < 1 || bot > ushort.MaxValue || (ushort)bot != bot)
            {
                return false;
            }

            for (int j = 0; j < i; ++j)
            {
                if (values[j * CrewStream.Width + (int)Readout.Bot] == bot)
                {
                    return false;
                }
            }

            if (same && AlreadyReceived((ushort)bot))
            {
                return false;
            }
        }

        if (!same)
        {
            if (Page != page || silence >= 1f)
            {
                Forget();
            }

            Total = total;
            Count = Math.Min(CrewStream.PageSize, total - page * CrewStream.PageSize);
            Page = page;
            newest = frame;
            received = 0;
            saved = 0;
            Watched = watched;
        }

        silence = 0;
        received |= bit;

        for (int i = 0; i < rows; ++i)
        {
            var row = values.Slice(i * CrewStream.Width, CrewStream.Width);
            int slot = offset + i;
            ushort bot = (ushort)row[(int)Readout.Bot];

            if (views[slot].Bot != bot)
            {
                MoveHistory(bot, slot);
            }

            views[slot].Receive(row, frame);
        }

        int chunks = (Count + CrewStream.PerPacket - 1) / CrewStream.PerPacket;

        if (received == (1 << chunks) - 1)
        {
            for (int i = Count; i < CrewStream.PageSize + saved; ++i)
            {
                if (views[i].HasServer)
                {
                    views[i].Forget();
                }
            }

            saved = 0;
        }

        return true;
    }

    private bool AlreadyReceived(ushort bot)
    {
        for (int i = 0; i < Count; ++i)
        {
            if ((received & (1 << (i / CrewStream.PerPacket))) != 0 && views[i].Bot == bot)
            {
                return true;
            }
        }

        return false;
    }

    private void MoveHistory(ushort bot, int slot)
    {
        for (int j = 0; j < CrewStream.PageSize + saved; ++j)
        {
            if (views[j].Bot == bot)
            {
                (views[slot], views[j]) = (views[j], views[slot]);
                return;
            }
        }

        if (views[slot].HasBot)
        {
            int spare = CrewStream.PageSize + saved++;
            (views[slot], views[spare]) = (views[spare], views[slot]);
            views[slot].Forget();
        }
    }
}
