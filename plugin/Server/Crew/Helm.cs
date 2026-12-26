using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;

namespace FlyBrainTrauma;

internal enum Bearing
{
    Hold,
    Start,
    End
}

internal sealed record Voyage(Character Captain, Bearing Bearing, Vector2 Post)
{
    public double Steered { get; set; } = Timing.TotalTime;
}

internal sealed class Helm : AIObjectiveOperateItem, IStaged
{
    private const float ThinkSeconds = 0.25f;
    private const float LookSeconds = 0.5f;
    private const float PlotSeconds = 5f;
    private const float RockReach = 9000f;
    private const float Berth = 1500f;
    private const float Notch = 5f;
    private static readonly StateTree<Helm> Plan = Draw();

    private readonly Steering helm;
    private readonly CrewScene scene;
    private readonly ItemComponent? lookout;
    private readonly StateTree<Helm>.Run run;
    private readonly List<System.Numerics.Vector2> route = new();
    private readonly List<Rock> rocks = new();
    private Voyage? voyage;
    private Pilot? pilot;
    private System.Numerics.Vector2 aim;
    private float think;
    private float look;
    private float plot;
    private bool arrived;

    public Helm(Character bot, Steering helm, AIObjectiveManager manager, Order? order, CrewScene scene)
        : base(helm, bot, manager, order?.Option ?? Identifier.Empty, requireEquip: false)
    {
        this.helm = helm;
        this.scene = scene;
        lookout = helm.Item.Components.FirstOrDefault(static part => part.Name == "Sonar");
        Override = order?.OrderGiver is { IsCommanding: true };
        Repeat = order != null;
        run = new StateTree<Helm>.Run(Plan, this);
    }

    public bool Lost { get; private set; }

    public string Stage
    {
        get
        {
            string course = voyage == null ? "" : voyage.Bearing switch
            {
                Bearing.End => ", bound for the destination",
                Bearing.Start => ", heading back",
                _ => ", holding position"
            };
            string leg = pilot == null ? "" : $", {route.Count} waypoints left, aiming {aim.X:0} {aim.Y:0}, push {pilot.Command.X * 100f:0} {pilot.Command.Y * 100f:0}" +
                (pilot.Clearance < RockReach ? $", rock {Math.Max(0f, pilot.Clearance) * Physics.DisplayToRealWorldRatio:0} m off" : "") + (Lost ? ", no route" : "");
            return $"{(run.Ended.Length == 0 ? run.Path : run.Ended)}{course}{leg}";
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "user")]
    private static extern ref Character? User(Steering helm);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "steeringAdjustSpeed")]
    private static extern ref float Quickness(Steering helm);

    public static Character? Hand(Steering helm) => User(helm);

    public static Bearing Course(Steering helm) => helm.MaintainPos || helm.PosToMaintain != null ? Bearing.Hold :
        helm.LevelEndSelected ? Bearing.End : helm.LevelStartSelected ? Bearing.Start : Bearing.Hold;

    public static bool Moored(Steering helm) =>
        helm.ControlledSub is { } ship && ship.DockedTo.Any(other => other.PhysicsBody?.BodyType == BodyType.Static);

    private bool Ready => character.SelectedItem == helm.Item && Hand(helm) == character && helm.Item.Condition > 0f &&
        helm.ControlledSub != null && Level.Loaded != null && !Moored(helm);

    private static StateTree<Helm> Draw()
    {
        var plan = new StateTree<Helm>("helm");
        var steer = plan.Root.Add("steer by hand", static job => job.Ready, enter: static job => job.Take(), tick: static (job, deltaTime) => job.Steer(deltaTime),
            exit: static job => job.scene.Relieve(job.helm));
        var approach = plan.Root.Add("take the helm", enter: static job => job.scene.Relieve(job.helm), tick: static (job, deltaTime) => job.Approach(deltaTime));

        steer.Go(plan.Root, static job => !job.Ready || job.helm.AutoPilot);
        approach.Go(plan.Root, static job => job.Ready);
        return plan;
    }

    protected override bool CheckObjectiveState() => base.CheckObjectiveState() || arrived && !Repeat;

    protected override void Act(float deltaTime)
    {
        if (run.Tick(deltaTime) != StateStatus.Running)
        {
            Abandon = true;
        }
    }

    public override void OnDeselected()
    {
        base.OnDeselected();
        scene.Relieve(helm);
    }

    public override void Reset()
    {
        base.Reset();
        scene.Relieve(helm);
        run.Reset();
        arrived = false;
    }

    private StateStatus Approach(float deltaTime)
    {
        base.Act(deltaTime);
        return StateStatus.Running;
    }

    private void Take()
    {
        var ship = helm.ControlledSub;
        var bearing = Option.Value switch
        {
            "navigatetodestination" => Bearing.End,
            "navigateback" => Bearing.Start,
            "maintainposition" => Bearing.Hold,
            _ => Course(helm)
        };
        voyage = scene.Embark(helm, new Voyage(character, bearing, helm.PosToMaintain ?? ship.WorldPosition));
        helm.AutoPilot = false;
        helm.SteeringInput = helm.TargetVelocity;
        GameLink.Sync(helm);
        Quickness(helm) = MathHelper.Lerp(0.2f, 1f, character.GetSkillLevel(Tags.HelmSkill) / 100f);

        Rectangle hull = ship.GetDockedBorders();
        pilot = new Pilot(new System.Numerics.Vector2(hull.Width, hull.Height) / 2f);
        route.Clear();
        aim = Center(ship);
        think = look = plot = 0f;
        Lost = false;
    }

    private StateStatus Steer(float deltaTime)
    {
        character.AIController.SteeringManager.Reset();
        HumanAIController.FaceTarget(helm.Item);
        lookout?.CrewAIOperate(deltaTime, character, this);
        voyage!.Steered = Timing.TotalTime;

        think -= deltaTime;
        look -= deltaTime;
        plot -= deltaTime;
        if (think > 0f)
        {
            return StateStatus.Running;
        }

        think = ThinkSeconds;
        var ship = helm.ControlledSub;
        var position = Center(ship);
        if (plot <= 0f)
        {
            plot = PlotSeconds;
            Chart(ship);
        }

        if (look <= 0f)
        {
            look = LookSeconds;
            Survey(ship, position);
        }

        Vector2 speed = ConvertUnits.ToDisplayUnits(ship.Velocity);
        var velocity = new System.Numerics.Vector2(speed.X, speed.Y);
        pilot!.Observe(velocity);
        aim = Lost ? position : pilot.Target(position, route, rocks);
        var push = pilot.Steer(position, velocity, aim, rocks) * 100f;
        if (MathF.Abs(push.X - helm.SteeringInput.X) > Notch || MathF.Abs(push.Y - helm.SteeringInput.Y) > Notch)
        {
            helm.SteeringInput = new Vector2(push.X, push.Y);
            GameLink.Sync(helm);
        }

        if (voyage.Bearing != Bearing.Hold && !Lost && System.Numerics.Vector2.Distance(position, route[^1]) < Berth ||
            AtExit(ship, voyage.Bearing))
        {
            arrived = true;
            scene.Arrive(helm, voyage.Bearing);
        }

        return StateStatus.Running;
    }

    public static bool AtExit(Submarine ship, Bearing bearing) => bearing == Bearing.End && ship.AtEndExit || bearing == Bearing.Start && ship.AtStartExit;

    private static System.Numerics.Vector2 Center(Submarine ship)
    {
        Rectangle hull = ship.GetDockedBorders();
        Vector2 place = ship.WorldPosition;
        return new System.Numerics.Vector2(place.X + hull.X + hull.Width / 2f, place.Y + hull.Y - hull.Height / 2f);
    }

    private void Chart(Submarine ship)
    {
        route.Clear();
        if (voyage!.Bearing == Bearing.Hold)
        {
            route.Add(new System.Numerics.Vector2(voyage.Post.X, voyage.Post.Y));
            return;
        }

        Vector2 goal = voyage.Bearing == Bearing.End ? Level.Loaded.EndExitPosition : Level.Loaded.StartExitPosition;
        Vector2 from = ConvertUnits.ToSimUnits(ship.WorldPosition);
        Vector2 to = ConvertUnits.ToSimUnits(goal);
        var path = scene.Charts.FindPath(from, to, startNodeFilter: static node => node.Waypoint.Tunnel is { Type: Level.TunnelType.MainPath });
        if (path.Unreachable)
        {
            path = scene.Charts.FindPath(from, to, errorMsgStr: "(Captain)");
        }

        foreach (WayPoint node in path.Nodes)
        {
            route.Add(new System.Numerics.Vector2(node.WorldPosition.X, node.WorldPosition.Y));
        }

        Lost = path.Unreachable || route.Count == 0;
    }

    private void Survey(Submarine ship, System.Numerics.Vector2 position)
    {
        rocks.Clear();
        foreach (var cell in Level.Loaded.GetCells(ship.WorldPosition, 4))
        {
            bool loose = cell.DoesDamage || cell.Body is { BodyType: BodyType.Dynamic };
            foreach (var edge in cell.Edges)
            {
                if (loose || edge.IsSolid)
                {
                    Mark(position, edge.Point1 + cell.Translation, edge.Point2 + cell.Translation, cell.DoesDamage);
                }
            }
        }

        foreach (Submarine other in Submarine.Loaded)
        {
            if (other == ship || ship.IsConnectedTo(other))
            {
                continue;
            }

            Rectangle hull = other.Borders;
            Vector2 corner = other.WorldPosition + new Vector2(hull.X, hull.Y);
            var right = new Vector2(hull.Width, 0f);
            var down = new Vector2(0f, -hull.Height);
            Mark(position, corner, corner + right, false);
            Mark(position, corner + right, corner + right + down, false);
            Mark(position, corner + right + down, corner + down, false);
            Mark(position, corner + down, corner, false);
        }
    }

    private void Mark(System.Numerics.Vector2 position, Vector2 start, Vector2 end, bool sharp)
    {
        var rock = new Rock(new System.Numerics.Vector2(start.X, start.Y), new System.Numerics.Vector2(end.X, end.Y), sharp);
        if (rock.AtLeast(position, System.Numerics.Vector2.Zero) < RockReach)
        {
            rocks.Add(rock);
        }
    }

    public static float? Toll(PathNode node, PathNode following) =>
        following.Waypoint?.Tunnel is { } tunnel && tunnel.Type != Level.TunnelType.MainPath ? 1000f : 0f;
}
