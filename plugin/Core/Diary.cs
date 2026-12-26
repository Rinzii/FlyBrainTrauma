using System;
using System.Collections.Generic;

namespace FlyBrainTrauma;

public sealed class Diary
{
    private const int Capacity = 8;
    private const float DreamSeconds = 10f;
    private readonly List<(uint Cue, int Feeling, string About)> day = new();
    private float slept;

    public int Count => day.Count;

    public void Note(uint cue, uint reward, uint punishment, string about)
    {
        int feeling = (int)reward - (int)punishment;
        if (cue == 0 || feeling == 0 || about.Length == 0)
        {
            return;
        }

        int known = day.FindIndex(entry => entry.Cue == cue);
        if (known >= 0)
        {
            if (Math.Abs(day[known].Feeling) > Math.Abs(feeling))
            {
                return;
            }

            day.RemoveAt(known);
        }
        else if (day.Count == Capacity)
        {
            int faintest = 0;
            for (int i = 1; i < day.Count; ++i)
            {
                if (Math.Abs(day[i].Feeling) < Math.Abs(day[faintest].Feeling))
                {
                    faintest = i;
                }
            }

            day.RemoveAt(faintest);
        }

        day.Add((cue, feeling, about));
    }

    public (uint Cue, int Feeling, string About)? Sleep(float seconds)
    {
        slept += seconds;
        if (slept < DreamSeconds || day.Count == 0)
        {
            return null;
        }

        slept = 0f;
        int vivid = 0;
        for (int i = 1; i < day.Count; ++i)
        {
            if (Math.Abs(day[i].Feeling) >= Math.Abs(day[vivid].Feeling))
            {
                vivid = i;
            }
        }

        var dream = day[vivid];
        day.RemoveAt(vivid);

        return dream;
    }

    public void Wake() => slept = 0f;

    public void Clear()
    {
        day.Clear();
        slept = 0f;
    }
}
