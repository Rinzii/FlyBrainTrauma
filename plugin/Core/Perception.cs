using System;
using System.Collections.Generic;

namespace FlyBrainTrauma;

public enum Medium : byte
{
    None,
    Sight,
    Voice,
    Radio
}

public static class Perception
{
    public static bool WithinSight(float distanceSquared, bool water, float obstruction)
    {
        float range = (water ? 400f : 1000f) * (1f - Math.Clamp(obstruction, 0f, 1f));
        return range > 0f && distanceSquared <= range * range;
    }

    public static float Muffling(float lowPass) => 0.3f * (1f - Math.Clamp(lowPass, 0f, 1f));

    public static float Clarity(float garble, float impairment, float noise, bool water)
    {
        float loss = garble / (water ? 0.55f : 1f) + impairment + noise;
        return loss is >= 0 and < 0.3f ? 1f - loss : 0f;
    }

    public static float Local(float garble, float pathRatio, bool connected, float impairment, float noise, bool water)
        => connected ? Clarity(MathF.Max(garble, pathRatio), impairment, noise, water) : 0f;

    public static float Radio(bool equippedAndWorking, bool canReceive, float garble, float impairment, float noise)
        => equippedAndWorking && canReceive ? Clarity(garble, impairment, noise, false) : 0f;
}

public sealed class SpatialBins<T> where T : class
{
    private readonly Dictionary<long, int> heads = new();
    private readonly List<(T Entity, int Next)> links = new();

    private static int Cell(float pos) => (int)MathF.Floor(pos / 1000f);
    private static long Key(int x, int y) => ((long)x << 32) | (uint)y;

    public void Clear()
    {
        heads.Clear();
        links.Clear();
    }

    public void Add(T entity, float x, float y)
    {
        long key = Key(Cell(x), Cell(y));
        int next = heads.GetValueOrDefault(key, -1);
        heads[key] = links.Count;
        links.Add((entity, next));
    }

    public void Near(float x, float y, List<T> neighbors, float range = 1000f)
    {
        neighbors.Clear();
        for (int i = Cell(x - range); i <= Cell(x + range); ++i)
        {
            for (int j = Cell(y - range); j <= Cell(y + range); ++j)
            {
                int index = heads.GetValueOrDefault(Key(i, j), -1);
                while (index != -1)
                {
                    var link = links[index];
                    neighbors.Add(link.Entity);
                    index = link.Next;
                }
            }
        }
    }
}
