using System;
using System.Collections.Generic;
using System.Numerics;

namespace FlyBrainTrauma;

public readonly record struct Rock(Vector2 Start, Vector2 End, bool Sharp = false)
{
    private const float Margin = 700f;
    private const float SharpMargin = 2500f;

    public float Berth => Sharp ? SharpMargin : Margin;

    public float AtLeast(Vector2 position, Vector2 halfSize) =>
        Vector2.Max(Vector2.Max(Vector2.Min(Start, End) - position, position - Vector2.Max(Start, End)) - halfSize, Vector2.Zero).Length();

    public float Gap(Vector2 position, Vector2 halfSize)
    {
        Vector2 start = Start - position;
        Vector2 along = End - Start;
        if (Crosses(start, along, halfSize))
        {
            return 0f;
        }

        float gap = MathF.Min(Outside(start, halfSize), Outside(start + along, halfSize));
        gap = MathF.Min(gap, MathF.Min(Reach(start, along, halfSize), Reach(start, along, -halfSize)));
        var corner = new Vector2(halfSize.X, -halfSize.Y);
        return MathF.Min(gap, MathF.Min(Reach(start, along, corner), Reach(start, along, -corner)));
    }

    private static bool Crosses(Vector2 start, Vector2 along, Vector2 halfSize)
    {
        float enter = 0f;
        float leave = 1f;
        return Clip(start.X, along.X, halfSize.X, ref enter, ref leave) && Clip(start.Y, along.Y, halfSize.Y, ref enter, ref leave);
    }

    private static bool Clip(float start, float along, float half, ref float enter, ref float leave)
    {
        if (MathF.Abs(along) < 0.001f)
        {
            return MathF.Abs(start) <= half;
        }

        float first = (-half - start) / along;
        float second = (half - start) / along;
        enter = MathF.Max(enter, MathF.Min(first, second));
        leave = MathF.Min(leave, MathF.Max(first, second));
        return enter <= leave;
    }

    private static float Outside(Vector2 offset, Vector2 halfSize) => Vector2.Max(Vector2.Abs(offset) - halfSize, Vector2.Zero).Length();

    private static float Reach(Vector2 start, Vector2 along, Vector2 corner)
    {
        float length = along.LengthSquared();
        float part = length <= 0f ? 0f : Math.Clamp(Vector2.Dot(corner - start, along) / length, 0f, 1f);
        return Vector2.Distance(corner, start + along * part);
    }
}

public sealed class SeaChart
{
    public const float Reach = Cell * (Side / 2 - 1);
    private const int Side = 51;
    private const float Cell = 500f;
    private const float Blocked = 20f;
    private const float Wary = 2f;

    private readonly float[] toll = new float[Side * Side];
    private readonly float[] seconds = new float[Side * Side];
    private readonly PriorityQueue<int, float> frontier = new();
    private Vector2 corner;
    private Vector2 aim;
    private float unit = 1f;

    public void Plot(Vector2 position, Vector2 target, Vector2 halfSize, Vector2 cruise, IReadOnlyList<Rock> rocks)
    {
        aim = target;
        unit = MathF.Max(cruise.X, cruise.Y);
        int column = Along(target.X - position.X);
        int row = Along(target.Y - position.Y);
        corner = target - new Vector2(column, row) * Cell;

        Array.Fill(toll, 1f);
        for (int i = 0; i < rocks.Count; ++i)
        {
            Mark(rocks[i], halfSize);
        }

        Array.Fill(seconds, float.MaxValue);
        frontier.Clear();
        seconds[row * Side + column] = 0f;
        frontier.Enqueue(row * Side + column, 0f);
        while (frontier.TryDequeue(out int cell, out float reached))
        {
            if (reached <= seconds[cell])
            {
                Spread(cell, reached, cruise);
            }
        }
    }

    public float Seconds(Vector2 position)
    {
        Vector2 place = (position - corner) / Cell;
        Vector2 inside = Vector2.Clamp(place, Vector2.Zero, new Vector2(Side - 1.001f));
        int column = (int)inside.X;
        int row = (int)inside.Y;
        float right = inside.X - column;
        float up = inside.Y - row;
        int cell = row * Side + column;
        float below = seconds[cell] + (seconds[cell + 1] - seconds[cell]) * right;
        float above = seconds[cell + Side] + (seconds[cell + Side + 1] - seconds[cell + Side]) * right;
        return below + (above - below) * up + Vector2.Distance(place, inside) * Cell / unit;
    }

    public Vector2 Onward(Vector2 position)
    {
        const float probe = Cell / 2f;
        Vector2 rest = aim - position;
        if (rest.Length() > Cell * 2f)
        {
            var slope = new Vector2(Seconds(position - new Vector2(probe, 0f)) - Seconds(position + new Vector2(probe, 0f)),
                Seconds(position - new Vector2(0f, probe)) - Seconds(position + new Vector2(0f, probe)));
            float steepest = MathF.Max(MathF.Abs(slope.X), MathF.Abs(slope.Y));
            if (steepest > 0.01f)
            {
                return slope / steepest;
            }
        }

        return rest / MathF.Max(rest.Length(), unit);
    }

    private static int Along(float offset) => Math.Clamp(Side / 2 + (int)MathF.Round(offset / Cell), 0, Side - 1);

    private void Mark(Rock rock, Vector2 halfSize)
    {
        Vector2 near = halfSize + new Vector2(rock.Berth);
        Vector2 low = (Vector2.Min(rock.Start, rock.End) - near - corner) / Cell;
        Vector2 high = (Vector2.Max(rock.Start, rock.End) + near - corner) / Cell;
        for (int row = Math.Max(0, (int)low.Y); row <= Math.Min(Side - 1, high.Y); ++row)
        {
            for (int column = Math.Max(0, (int)low.X); column <= Math.Min(Side - 1, high.X); ++column)
            {
                float gap = rock.Gap(corner + new Vector2(column, row) * Cell, halfSize);
                float closeness = MathF.Max(0f, 1f - gap / rock.Berth);
                float charge = gap <= 0f ? Blocked : 1f + Wary * closeness * closeness;
                toll[row * Side + column] = MathF.Max(toll[row * Side + column], charge);
            }
        }
    }

    private void Spread(int cell, float reached, Vector2 cruise)
    {
        int column = cell % Side;
        int row = cell / Side;
        for (int up = -1; up <= 1; ++up)
        {
            for (int right = -1; right <= 1; ++right)
            {
                int x = column + right;
                int y = row + up;
                if (up == 0 && right == 0 || x < 0 || y < 0 || x >= Side || y >= Side)
                {
                    continue;
                }

                int next = y * Side + x;
                float step = Cell * MathF.Max(MathF.Abs(right) / cruise.X, MathF.Abs(up) / cruise.Y);
                float total = reached + step * (toll[cell] + toll[next]) / 2f;
                if (total < seconds[next])
                {
                    seconds[next] = total;
                    frontier.Enqueue(next, total);
                }
            }
        }
    }
}
