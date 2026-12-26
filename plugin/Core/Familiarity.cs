using System;
using System.Collections.Generic;

namespace FlyBrainTrauma;

public sealed class Familiarity(float fadeSeconds)
{
    private const int Capacity = 128;
    private const float Faint = 0.01f;
    private const float UpdatesPerSecond = 60f;
    private readonly Dictionary<ulong, (float Level, ulong At)> known = new();

    public int Count => known.Count;

    public float Of(ulong key, ulong update)
    {
        float level = Level(key, update);
        return level < Faint ? 0f : level;
    }

    public void Expose(ulong key, float amount, ulong update)
    {
        known[key] = (Math.Clamp(Level(key, update) + amount, 0f, 1f), update);
        if (known.Count > Capacity)
        {
            Forget(key, update);
        }
    }

    public void Clear() => known.Clear();

    private float Level(ulong key, ulong update) => known.TryGetValue(key, out var memory) ? Faded(memory, update) : 0f;

    private float Faded((float Level, ulong At) memory, ulong update) =>
        memory.Level * CcMath.Exp((float)(update - memory.At) / (-fadeSeconds * UpdatesPerSecond));

    private void Forget(ulong latest, ulong update)
    {
        ulong faintest = latest;
        float least = float.MaxValue;
        foreach (var (key, memory) in known)
        {
            float level = Faded(memory, update);
            if (key != latest && level < least)
            {
                least = level;
                faintest = key;
            }
        }

        known.Remove(faintest);
    }
}
