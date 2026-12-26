using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Extensions;
using Barotrauma.Items.Components;
using Barotrauma.MapCreatures.Behavior;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace FlyBrainTrauma;

internal sealed class Prune : AIObjective, IStaged
{
    private const float Near = 0.85f;
    private const float Headroom = 90f;
    private const float Drift = 150f;
    private const float BareReach = 200f;
    private const float PatienceSeconds = 10f;
    private const float StallSeconds = 4f;
    private const int Retreat = 5;
    private static readonly Identifier Welder = "weldingequipment".ToIdentifier();
    private static readonly Identifier Cutter = "cuttingequipment".ToIdentifier();
    private static readonly StateTree<Prune> Plan = Draw();

    private readonly Hull room;
    private readonly StateTree<Prune>.Run run;
    private readonly HashSet<BallastFloraBranch> hopeless = new();
    private AIObjectiveGetItem? fetch;
    private AIObjectiveContainItem? refuel;
    private AIObjectiveGoTo? path;
    private Item? tool;
    private RepairTool? burner;
    private BallastFloraBranch? target;
    private Vector2 spot;
    private float distance;
    private float reach;
    private bool equipped;
    private bool fueled;
    private bool open;
    private bool lost;
    private float weakest;
    private float stalled;
    private float chasing;
    private int depth;
    private bool burned;

    public Prune(Character bot, Hull room, AIObjectiveManager manager) : base(bot, manager, 1f)
    {
        this.room = room;
        run = new StateTree<Prune>.Run(Plan, this);
    }

    public override Identifier Identifier { get; set; } = "prune".ToIdentifier();
    public override bool ForceRun => true;
    public override bool KeepDivingGearOn => true;
    protected override bool ConcurrentObjectives => true;
    protected override bool CheckObjectiveState() => Seen && !CrewSenses.Overgrown(character, room);

    public string Stage => $"{(run.Ended.Length == 0 ? run.Path : run.Ended)} for {run.Elapsed:0.0} s{(target == null ? ", no branch it can reach" : $", branch {target.BranchDepth} from the root at {target.Health:0} health")}";
    private bool Seen => character.AIController is FlyCrewController crew && crew.Scene.Rooms.Contains(room);
    private bool Ready => equipped && fueled;
    private bool InRange => open && distance < reach;
    private bool Close => open && distance < reach * Near;

    private static StateTree<Prune> Draw()
    {
        var plan = new StateTree<Prune>("prune");
        var look = plan.Root.Add("look", static job => job.target == null, tick: static (job, _) => job.Travel(), exit: static job => job.DropPath());
        var clear = plan.Root.Add("clear", static job => job.Ready);
        var cut = clear.Add("cut", static job => job.Close, tick: static (job, deltaTime) => job.Cut(deltaTime));
        var approach = clear.Add("approach", tick: static (job, deltaTime) => job.Approach(deltaTime), exit: static job => job.DropPath());
        var fuel = plan.Root.Add("fuel", static job => job.tool != null && !job.fueled, tick: static (job, _) => job.Refuel(),
            exit: static job => job.RemoveSubObjective(ref job.refuel));
        var equip = plan.Root.Add("equip", tick: static (job, _) => job.Equip(), exit: static job => job.RemoveSubObjective(ref job.fetch));

        plan.Root.Go(look, static job => job.target == null);
        look.Go(plan.Root, static job => job.target != null);
        clear.Go(plan.Root, static job => !job.Ready);
        cut.Go(approach, static job => job.Ready && !job.InRange);
        cut.Go(clear, on: StateTrigger.Succeeded);
        approach.Go(cut, static job => job.Ready && job.Close);
        approach.Go(clear, on: StateTrigger.Succeeded);
        fuel.Go(plan.Root, static job => job.fueled);
        equip.Go(plan.Root, static job => job.equipped);
        return plan;
    }

    protected override void Act(float deltaTime)
    {
        if (character.CurrentHull == null || character.Submarine is not { } ship)
        {
            Abandon = true;
            return;
        }

        tool = Carried();
        burner = tool?.GetComponent<RepairTool>();
        equipped = tool != null && character.HasEquippedItem(tool);
        fueled = burner != null && burner.HasRequiredContainedItems(character, addMessage: false);
        reach = burner?.CalculateReach(character) ?? BareReach;

        if (target == null || !CrewSenses.Attached(target) || hopeless.Contains(target))
        {
            if (burned && target != null && !hopeless.Contains(target))
            {
                depth = Math.Max(0, depth - Retreat);
            }

            target = Pick();
            burned = false;
            weakest = float.MaxValue;
            stalled = 0f;
            chasing = 0f;
        }

        if (target == null && Seen)
        {
            Abandon = true;
            return;
        }

        Vector2 from = character.AnimController.AimSourceWorldPos;
        spot = target != null ? Position(target) : room.WorldPosition;
        distance = Vector2.Distance(from, spot);
        open = Submarine.PickBody(ConvertUnits.ToSimUnits(from - ship.Position), ConvertUnits.ToSimUnits(spot - ship.Position),
            collisionCategory: Physics.CollisionWall) == null;
        if (run.Tick(deltaTime) != StateStatus.Running)
        {
            Abandon = true;
        }
    }

    public override void Reset()
    {
        base.Reset();
        run.Reset();
        hopeless.Clear();
        depth = 0;
        burned = false;
        target = null;
        lost = false;
    }

    private static Vector2 Position(BallastFloraBranch branch) => branch.ParentBallastFlora!.GetWorldPosition() + branch.Position;

    private Item? Carried()
    {
        Item? best = null;
        int most = -1;
        foreach (Item item in character.Inventory.FindAllItems(item => item.HasTag(Welder) || item.HasTag(Cutter), recursive: true))
        {
            if (item.GetComponent<RepairTool>() is not { FireDamage: > 0f } heat)
            {
                continue;
            }

            int worth = (heat.HasRequiredContainedItems(character, addMessage: false) ? 2 : 0) + (character.HasEquippedItem(item) ? 1 : 0);
            if (worth > most)
            {
                best = item;
                most = worth;
            }
        }

        return best;
    }

    private BallastFloraBranch? Pick()
    {
        float ceiling = room.WaterPercentage > 50f ? float.MaxValue : room.WorldRect.Y - room.WorldRect.Height + Headroom + reach * Near;
        BallastFloraBranch? best = null;
        float nearest = float.MaxValue;
        foreach (var flora in BallastFloraBehavior.EntityList)
        {
            foreach (var branch in flora.Branches)
            {
                if (branch.CurrentHull != room || branch.BranchDepth < depth || !CrewSenses.Attached(branch) || hopeless.Contains(branch) || Position(branch).Y > ceiling)
                {
                    continue;
                }

                float away = Vector2.DistanceSquared(Position(branch), character.WorldPosition);
                if (best == null || branch.BranchDepth < best.BranchDepth || branch.BranchDepth == best.BranchDepth && away < nearest)
                {
                    best = branch;
                    nearest = away;
                }
            }
        }

        return best;
    }

    private StateStatus Equip()
    {
        TryAddSubObjective(ref fetch, () => tool != null
            ? new AIObjectiveGetItem(character, tool, objectiveManager, equip: true)
            : new AIObjectiveGetItem(character, new[] { Welder, Cutter }, objectiveManager, equip: true, spawnItemIfNotFound: character.CanSpawnMissingItems),
            onAbandon: () => lost = true,
            onCompleted: () => RemoveSubObjective(ref fetch));
        return lost ? StateStatus.Failed : StateStatus.Running;
    }

    private StateStatus Refuel()
    {
        if (tool?.GetComponent<ItemContainer>() is not { } chamber)
        {
            return StateStatus.Failed;
        }

        TryAddSubObjective(ref refuel, () => new AIObjectiveContainItem(character, tool.HasTag(Welder) ? Tags.WeldingFuel : Tags.OxygenSource, chamber,
            objectiveManager, spawnItemIfNotFound: character.CanSpawnMissingItems)
        {
            RemoveExisting = true
        },
        onAbandon: () => lost = true,
        onCompleted: () => RemoveSubObjective(ref refuel));
        return lost ? StateStatus.Failed : StateStatus.Running;
    }

    private StateStatus Cut(float deltaTime)
    {
        if (!Ready || target == null || tool!.body == null)
        {
            return StateStatus.Running;
        }

        SteeringManager.Reset();
        Vector2 toward = spot - character.AnimController.AimSourceWorldPos;
        if (character.AnimController is HumanoidAnimController { InWater: false } human && MathF.Abs(toward.X) < 100f && toward.Y is < 0f and > -150f)
        {
            human.Crouch();
        }

        character.CursorPosition = spot - character.Submarine.Position;
        character.SetInput(InputType.Aim, false, true);
        if (VectorExtensions.Angle(VectorExtensions.Forward(tool.body.TransformedRotation), spot - tool.WorldPosition) < MathHelper.PiOver4 && !Blocked())
        {
            character.SetInput(tool.IsShootable ? InputType.Shoot : InputType.Use, false, true);
            burner!.Use(deltaTime, character);
            burned = true;
        }

        stalled = target.Health < weakest ? 0f : stalled + deltaTime;
        weakest = MathF.Min(weakest, target.Health);
        if (stalled <= StallSeconds)
        {
            return StateStatus.Running;
        }

        if (burned)
        {
            depth = target.BranchDepth + Retreat;
        }

        return GiveUp();
    }

    private bool Blocked()
    {
        Vector2 muzzle = tool!.SimPosition;
        Vector2 beam = Vector2.Normalize(ConvertUnits.ToSimUnits(spot - character.Submarine.Position) - muzzle) * ConvertUnits.ToSimUnits(reach);
        foreach (var body in Submarine.PickBodies(muzzle, muzzle + beam, collisionCategory: Physics.CollisionCharacter | Physics.CollisionWall))
        {
            if ((body.UserData as Item)?.GetComponent<Door>() != null)
            {
                return true;
            }

            if ((body.UserData as Character ?? (body.UserData as Limb)?.character) is { } other && other != character && HumanAIController.IsFriendly(character, other))
            {
                return true;
            }
        }

        return false;
    }

    private StateStatus Approach(float deltaTime)
    {
        if (target != null && character.CurrentHull == room)
        {
            chasing += deltaTime;
            if (chasing > PatienceSeconds)
            {
                return GiveUp();
            }

            if (!character.InWater && !character.IsClimbing && MathF.Abs(spot.X - character.WorldPosition.X) > ConvertUnits.ToDisplayUnits(0.1f) &&
                character.WorldPosition.Y - (room.WorldRect.Y - room.WorldRect.Height) < Drift)
            {
                DropPath();
                SteeringManager.Reset();
                SteeringManager.SteeringManual(deltaTime, new Vector2(MathF.Sign(spot.X - character.WorldPosition.X), 0f));
                return StateStatus.Running;
            }
        }

        return Travel();
    }

    private StateStatus Travel()
    {
        if (path != null && Vector2.Distance(path.Target.WorldPosition, spot) > Drift)
        {
            DropPath();
        }

        TryAddSubObjective(ref path, () => new AIObjectiveGoTo(new OrderTarget(spot, room), character, objectiveManager, minimumCloseEnoughDistance: reach * Near)
        {
            SpeakIfFails = false,
            requiredCondition = () => character.CurrentHull == room || Close
        },
        onAbandon: () => lost = true,
        onCompleted: DropPath);
        return lost ? StateStatus.Failed : StateStatus.Running;
    }

    private StateStatus GiveUp()
    {
        hopeless.Add(target!);
        return StateStatus.Succeeded;
    }

    private void DropPath() => RemoveSubObjective(ref path);
}
