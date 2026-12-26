using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class PilotTests
{
    private static readonly Vector2 Hull = new(2000f, 700f);

    private sealed class Boat(Vector2 position, Vector2 cruise, Vector2 lag, Vector2 current = default)
    {
        public Vector2 Position = position;
        public Vector2 Velocity;

        public void Move(Vector2 push, float seconds)
        {
            Velocity += (push * cruise + current - Velocity) * seconds / lag;
            Position += Velocity * seconds;
        }
    }

    private static float Clear(Vector2 position, IEnumerable<Rock> rocks) => Clear(position, rocks, Hull);

    private static float Clear(Vector2 position, IEnumerable<Rock> rocks, Vector2 hull)
    {
        float nearest = float.MaxValue;
        foreach (Rock rock in rocks)
        {
            for (float part = 0f; part <= 1f; part += 0.02f)
            {
                Vector2 past = Vector2.Abs(Vector2.Lerp(rock.Start, rock.End, part) - position) - hull;
                nearest = MathF.Min(nearest, past.X <= 0f && past.Y <= 0f ? 0f : Vector2.Max(past, Vector2.Zero).Length());
            }
        }

        return nearest;
    }

    private static (bool Arrived, float Closest, string Where) Sail(Boat boat, Vector2[] route, Rock[] rocks, float limit, Vector2? size = null)
    {
        const float step = 0.25f;
        Vector2 hull = size ?? Hull;
        var pilot = new Pilot(hull);
        float closest = float.MaxValue;
        string where = "";
        for (float time = 0f; time < limit; time += step)
        {
            Vector2[] rest = route[Math.Max(0, Array.IndexOf(route, route.MinBy(node => Vector2.Distance(node, boat.Position))) - 1)..];
            pilot.Observe(boat.Velocity);
            Vector2 push = pilot.Steer(boat.Position, boat.Velocity, pilot.Target(boat.Position, rest, rocks), rocks);
            boat.Move(push, step);
            float clear = Clear(boat.Position, rocks, hull);
            if (clear < closest)
            {
                closest = clear;
                where = $"{clear:0} clear at {boat.Position:0} moving {boat.Velocity:0} pushing {push:0.0} after {time:0} s";
            }

            if (Vector2.Distance(boat.Position, route[^1]) < 600f)
            {
                return (true, closest, where);
            }
        }

        return (false, closest, where);
    }

    private static Rock[] Tunnel(Vector2[] route, float half)
    {
        var walls = new List<Rock>();
        foreach (float side in new[] { half, -half })
        {
            for (int i = 1; i < route.Length; ++i)
            {
                walls.Add(new Rock(route[i - 1] + new Vector2(0f, side), route[i] + new Vector2(0f, side)));
            }
        }

        return walls.ToArray();
    }

    [Fact]
    public void OpenWaterIsCrossedAtFullSpeed()
    {
        var boat = new Boat(Vector2.Zero, new Vector2(300f, 200f), new Vector2(5f, 7f));
        Assert.True(Sail(boat, [new Vector2(30000f, 0f)], [], 120f).Arrived);
    }

    [Theory]
    [InlineData(300f, 200f, 5f, 7f, 0f)]
    [InlineData(500f, 150f, 8f, 12f, 0f)]
    [InlineData(300f, 200f, 5f, 7f, -60f)]
    public void WindingTunnelIsSailedWithoutTouching(float fast, float climb, float lagX, float lagY, float sink)
    {
        Vector2[] route = [Vector2.Zero, new(12000f, 0f), new(22000f, -6000f), new(34000f, -6000f), new(44000f, 1500f), new(56000f, 1500f)];
        var boat = new Boat(Vector2.Zero, new Vector2(fast, climb), new Vector2(lagX, lagY), new Vector2(0f, sink));
        var (arrived, closest, where) = Sail(boat, route, Tunnel(route, 3200f), 600f);
        Assert.True(arrived, where);
        Assert.True(closest > 0f, where);
    }

    [Fact]
    public void RockInTheWayIsPassed()
    {
        Rock[] rock = [new(new(9000f, 1200f), new(11000f, 0f)), new(new(11000f, 0f), new(9000f, -1500f)), new(new(9000f, -1500f), new(9000f, 1200f))];
        var boat = new Boat(Vector2.Zero, new Vector2(300f, 200f), new Vector2(5f, 7f));
        var (arrived, closest, where) = Sail(boat, [new Vector2(24000f, 0f)], rock, 400f);
        Assert.True(arrived, where);
        Assert.True(closest > 0f, where);
    }

    private static Rock[] Island(params float[] corners)
    {
        var rocks = new Rock[corners.Length / 2];
        for (int i = 0; i < rocks.Length; ++i)
        {
            int next = (i + 1) % rocks.Length;
            rocks[i] = new Rock(new Vector2(corners[2 * i], corners[2 * i + 1]), new Vector2(corners[2 * next], corners[2 * next + 1]));
        }

        return rocks;
    }

    [Theory]
    [InlineData(94187f, 26149f)]
    [InlineData(94900f, 25700f)]
    [InlineData(97084f, 27018f)]
    public void LooseIceAcrossTheRouteIsRounded(float x, float y)
    {
        Rock[] ice = Island(93861f, 27586f, 93904f, 28390f, 95163f, 28889f, 96004f, 28390f, 94665f, 27832f);
        Vector2[] route = [new(94706f, 26241f), new(94762f, 29517f), new(95762f, 31099f), new(96418f, 33510f), new(97498f, 34619f), new(98926f, 34207f), new(101721f, 35235f)];
        var (arrived, closest, where) = Sail(new Boat(new Vector2(x, y), new Vector2(240f, 190f), new Vector2(8f, 12f)), route, ice, 200f, new Vector2(2000f, 518.5f));
        Assert.True(arrived, where);
        Assert.True(closest > 0f, where);
    }

    [Theory]
    [InlineData(108218f, 39997f)]
    [InlineData(107512f, 40257f)]
    public void LooseIceBesideTheRouteIsRounded(float x, float y)
    {
        Rock[] ice = Island(106919f, 43829f, 107180f, 44222f, 107545f, 44194f, 107770f, 43829f, 107935f, 43075f, 107180f, 43434f, 106933f, 43582f);
        Vector2[] route = [new(107185f, 41312f), new(106421f, 43758f), new(107628f, 44894f), new(108906f, 44834f), new(110071f, 45173f), new(111250f, 45465f), new(112567f, 44309f)];
        var (arrived, closest, where) = Sail(new Boat(new Vector2(x, y), new Vector2(240f, 190f), new Vector2(8f, 12f)), route, ice, 200f, new Vector2(2000f, 518.5f));
        Assert.True(arrived, where);
        Assert.True(closest > 0f, where);
    }

    [Fact]
    public void ASubPinnedAgainstRockBacksOff()
    {
        Rock[] wall = [new(new(1900f, -9000f), new(1900f, 2500f))];
        var (arrived, _, where) = Sail(new Boat(Vector2.Zero, new Vector2(300f, 200f), new Vector2(5f, 7f)), [new Vector2(9000f, 0f)], wall, 300f);
        Assert.True(arrived, where);
    }

    [Fact]
    public void SharpIceIsGivenAWiderBerth()
    {
        float Pass(bool sharp)
        {
            Rock[] spire = [new(new(12000f, -9000f), new(12000f, -1200f), sharp)];
            var boat = new Boat(Vector2.Zero, new Vector2(300f, 200f), new Vector2(5f, 7f));
            return Sail(boat, [new Vector2(24000f, 0f)], spire, 400f).Closest;
        }

        Assert.True(Pass(true) > Pass(false) + 200f);
    }

    [Fact]
    public void HoldingStationAgainstACurrentStaysClose()
    {
        const float step = 0.25f;
        var pilot = new Pilot(Hull);
        var boat = new Boat(new Vector2(1500f, 800f), new Vector2(300f, 200f), new Vector2(5f, 7f), new Vector2(40f, -40f));
        for (float time = 0f; time < 240f; time += step)
        {
            pilot.Observe(boat.Velocity);
            boat.Move(pilot.Steer(boat.Position, boat.Velocity, Vector2.Zero, []), step);
        }

        Assert.InRange(boat.Position.Length(), 0f, 700f);
    }

    [Theory]
    [InlineData(100f)]
    [InlineData(250f)]
    public void ATightGapIsPassedCleanly(float room)
    {
        const float step = 0.25f;
        float wall = Hull.Y + room;
        Rock[] rocks =
        [
            new(new Vector2(12000f, wall), new Vector2(18000f, wall)), new(new Vector2(12000f, wall), new Vector2(12000f, 12000f)),
            new(new Vector2(18000f, wall), new Vector2(18000f, 12000f)), new(new Vector2(12000f, -wall), new Vector2(18000f, -wall)),
            new(new Vector2(12000f, -wall), new Vector2(12000f, -12000f)), new(new Vector2(18000f, -wall), new Vector2(18000f, -12000f))
        ];
        var boat = new Boat(Vector2.Zero, new Vector2(700f, 400f), new Vector2(8f, 12f));
        var pilot = new Pilot(Hull);
        float closest = float.MaxValue;
        for (float time = 0f; time < 240f && boat.Position.X < 24000f; time += step)
        {
            pilot.Observe(boat.Velocity);
            boat.Move(pilot.Steer(boat.Position, boat.Velocity, pilot.Target(boat.Position, [new Vector2(40000f, 0f)], rocks), rocks), step);
            closest = MathF.Min(closest, Clear(boat.Position, rocks));
        }

        Assert.True(boat.Position.X >= 24000f, $"stopped at {boat.Position:0}");
        Assert.True(closest > 0f, "scraped the rock");
    }

    [Fact]
    public void LegFollowsTheNearestStretch()
    {
        Vector2[] route = [new(0f, 0f), new(3000f, 0f), new(3000f, 3000f)];
        Assert.Equal(0, Pilot.Leg(new Vector2(-500f, 0f), route));
        Assert.Equal(1, Pilot.Leg(new Vector2(1000f, 400f), route));
        Assert.Equal(2, Pilot.Leg(new Vector2(3200f, 1500f), route));
        Assert.Equal(0, Pilot.Leg(Vector2.Zero, []));
    }

    [Fact]
    public void RockGapIsMeasuredFromTheHull()
    {
        var hull = new Vector2(2000f, 500f);
        Assert.Equal(0f, new Rock(new(1000f, -900f), new(2600f, -200f)).Gap(Vector2.Zero, hull));
        Assert.Equal(300f, new Rock(new(-9000f, 800f), new(9000f, 800f)).Gap(Vector2.Zero, hull), 1f);
        Assert.Equal(500f, new Rock(new(2300f, 900f), new(2300f, 9000f)).Gap(Vector2.Zero, hull), 1f);
    }

    [Fact]
    public void AimWalksAlongTheRoute()
    {
        Vector2[] route = [new(1000f, 0f), new(1000f, 1000f)];
        Assert.Equal(new Vector2(500f, 0f), Pilot.Aim(Vector2.Zero, route, 0, 500f));
        Assert.Equal(new Vector2(1000f, 500f), Pilot.Aim(Vector2.Zero, route, 0, 1500f));
        Assert.Equal(new Vector2(1000f, 1000f), Pilot.Aim(Vector2.Zero, route, 0, 9000f));
        Assert.Equal(new Vector2(5f, 5f), Pilot.Aim(new Vector2(5f, 5f), [], 0, 9000f));
    }
}
