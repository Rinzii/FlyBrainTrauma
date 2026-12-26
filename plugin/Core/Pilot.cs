using System;
using System.Collections.Generic;
using System.Numerics;

namespace FlyBrainTrauma;

public sealed class Pilot(Vector2 halfSize)
{
    private const int Headings = 16;
    private const int Steps = 30;
    private const float StepSeconds = 1f;
    private const float Crash = 60f;
    private const float Fear = 16f;
    private const float Restless = 0.25f;
    private const float SlowestCruise = 100f;
    private const float FastestCruise = 900f;
    private const float Learning = 0.05f;
    private const float Settling = 8f;
    private const float Doubling = 4000f;
    private const float Lookahead = 5400f;
    private const float Longest = 20000f;
    private const float Stride = 600f;
    private const float Room = 350f;
    private static readonly (float Speed, int Lead)[] Moves = [(1f, 6), (1f, 16), (1f, Steps), (0.5f, Steps), (0.2f, Steps)];
    private static readonly Vector2 Sluggish = new(8f, 12f);
    private readonly SeaChart chart = new();
    private Vector2 cruise = new(300f, 200f);

    public Vector2 Command { get; private set; }
    public float Clearance { get; private set; } = float.MaxValue;

    public static int Leg(Vector2 position, IReadOnlyList<Vector2> route)
    {
        int leg = 0;
        float nearest = route.Count == 0 ? 0f : Vector2.Distance(position, route[0]);
        float beyond = 0f;
        for (int i = 1; i < route.Count && beyond < Doubling; ++i)
        {
            Vector2 along = route[i] - route[i - 1];
            float length = along.LengthSquared();
            float part = length <= 0f ? 1f : Math.Clamp(Vector2.Dot(position - route[i - 1], along) / length, 0f, 1f);
            float away = Vector2.Distance(position, route[i - 1] + along * part);
            beyond += along.Length();
            if (part > 0f && away <= nearest)
            {
                nearest = away;
                beyond = along.Length() * (1f - part);
                leg = i;
            }
        }

        return leg;
    }

    public static Vector2 Aim(Vector2 position, IReadOnlyList<Vector2> route, int next, float ahead)
    {
        Vector2 from = position;
        for (int i = next; i < route.Count; ++i)
        {
            float leg = Vector2.Distance(from, route[i]);
            if (leg >= ahead)
            {
                return from + (route[i] - from) * (ahead / leg);
            }

            ahead -= leg;
            from = route[i];
        }

        return from;
    }

    public Vector2 Target(Vector2 position, IReadOnlyList<Vector2> route, IReadOnlyList<Rock> rocks)
    {
        int next = Leg(position, route);
        for (float ahead = Lookahead; ahead <= Longest; ahead += Stride)
        {
            Vector2 place = Aim(position, route, next, ahead);
            if (Vector2.Distance(position, place) < SeaChart.Reach && Gap(place, rocks) > Room)
            {
                return place;
            }
        }

        for (float ahead = Lookahead - Stride; ahead > 0f; ahead -= Stride)
        {
            Vector2 place = Aim(position, route, next, ahead);
            if (Gap(place, rocks) > Room)
            {
                return place;
            }
        }

        return Aim(position, route, next, Lookahead);
    }

    public void Observe(Vector2 velocity)
    {
        cruise = new Vector2(Learn(cruise.X, velocity.X, Command.X), Learn(cruise.Y, velocity.Y, Command.Y));
    }

    public Vector2 Steer(Vector2 position, Vector2 velocity, Vector2 aim, IReadOnlyList<Rock> rocks)
    {
        chart.Plot(position, aim, halfSize, cruise, rocks);
        Clearance = Gap(position, rocks);
        Vector2 best = Vector2.Zero;
        float cheapest = Cost(position, velocity, rocks, Vector2.Zero, Steps, float.MaxValue);
        foreach (var (speed, lead) in Moves)
        {
            for (int i = 0; i < Headings; ++i)
            {
                float angle = i * MathF.Tau / Headings;
                var heading = new Vector2(CcMath.Cos(angle), CcMath.Cos(angle - MathF.PI / 2f));
                Vector2 push = heading * (speed / MathF.Max(MathF.Abs(heading.X), MathF.Abs(heading.Y)));
                float cost = Cost(position, velocity, rocks, push, lead, cheapest);
                if (cost < cheapest)
                {
                    cheapest = cost;
                    best = push;
                }
            }
        }

        Command = best;
        return best;
    }

    private static float Learn(float known, float speed, float push) => MathF.Abs(push) > 0.45f && speed * push > 0f
        ? Math.Clamp(known + (MathF.Abs(speed / push) - known) * Learning, SlowestCruise, FastestCruise) : known;

    private float Cost(Vector2 position, Vector2 velocity, IReadOnlyList<Rock> rocks, Vector2 push, int lead, float limit)
    {
        float cost = Vector2.Distance(push, Command) * Restless;
        Vector2 goal = push * cruise;
        int horizon = Math.Clamp((int)(Settling + chart.Seconds(position)), (int)Settling, Steps);
        bool touching = Clearance <= 0f;
        for (int i = 1; i <= Steps; ++i)
        {
            if (i > lead)
            {
                goal = chart.Onward(position) * cruise;
            }

            velocity += (goal - velocity) * StepSeconds / Sluggish;
            position += velocity * StepSeconds;
            if (i <= horizon)
            {
                cost += chart.Seconds(position) / horizon;
            }

            float danger = Danger(position, rocks);
            if (danger >= 1f && !touching)
            {
                return cost + Crash * (Steps + 1 - i) / Steps + Crash;
            }

            touching &= danger >= 1f;
            cost += (touching ? Crash : Fear * danger * danger * 2f) / Steps;
            if (cost >= limit)
            {
                return cost;
            }
        }

        return cost;
    }

    private float Danger(Vector2 position, IReadOnlyList<Rock> rocks)
    {
        float danger = 0f;
        for (int i = 0; i < rocks.Count; ++i)
        {
            Rock rock = rocks[i];
            if (1f - rock.AtLeast(position, halfSize) / rock.Berth > danger)
            {
                danger = MathF.Max(danger, 1f - rock.Gap(position, halfSize) / rock.Berth);
            }
        }

        return danger;
    }

    private float Gap(Vector2 position, IReadOnlyList<Rock> rocks)
    {
        float nearest = float.MaxValue;
        for (int i = 0; i < rocks.Count; ++i)
        {
            if (rocks[i].AtLeast(position, halfSize) < nearest)
            {
                nearest = MathF.Min(nearest, rocks[i].Gap(position, halfSize));
            }
        }

        return nearest;
    }
}
