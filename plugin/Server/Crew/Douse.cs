using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Extensions;
using Barotrauma.Items.Components;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace FlyBrainTrauma;

internal interface IStaged
{
    string Stage { get; }
}

internal sealed class Douse : AIObjectiveExtinguishFire, IStaged
{
    private const float Reach = 0.8f;
    private const float Clearance = 60f;
    private const float Drift = 150f;
    private const float StallSeconds = 1.5f;
    private const float GlanceSeconds = 0.5f;
    private static readonly StateTree<Douse> Plan = Draw();

    private readonly Hull room;
    private readonly StateTree<Douse>.Run run;
    private readonly HashSet<Item> spares = new();
    private AIObjectiveGoTo? path;
    private Item? bottle;
    private RepairTool? nozzle;
    private FireSource? fire;
    private Vector2 edge;
    private float distance;
    private bool burning;
    private bool seen;
    private bool lost;
    private float sway;
    private float smallest = float.MaxValue;
    private float stalled;
    private float glance;

    public Douse(Character bot, Hull room, AIObjectiveManager manager) : base(bot, room, manager)
    {
        this.room = room;
        run = new StateTree<Douse>.Run(Plan, this);
    }

    public string Stage => $"{(run.Ended.Length == 0 ? run.Path : run.Ended)} for {run.Elapsed:0.0} s";
    private bool Ready => nozzle != null;
    private bool Stalled => stalled > StallSeconds;
    private bool InRange => seen && distance < nozzle!.Range;
    private bool Close => seen && distance < nozzle!.Range * Reach;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "getExtinguisherObjective")]
    private static extern ref AIObjectiveGetItem? Search(AIObjectiveExtinguishFire job);

    private static StateTree<Douse> Draw()
    {
        var plan = new StateTree<Douse>("douse");
        var fight = plan.Root.Add("fight", static job => job.Ready, tick: static (job, deltaTime) => job.Spray(deltaTime));
        var escape = fight.Add("escape", static job => job.burning, tick: static (job, deltaTime) => job.Escape(deltaTime));
        var advance = fight.Add("advance", static job => job.Stalled, tick: static (job, deltaTime) => job.Advance(deltaTime), exit: static job => job.DropPath());
        var hold = fight.Add("hold", static job => job.Close, tick: static (job, _) => job.Hold());
        var approach = fight.Add("approach", tick: static (job, deltaTime) => job.Approach(deltaTime), exit: static job => job.DropPath());
        var equip = plan.Root.Add("equip", tick: static (job, deltaTime) => job.Equip(deltaTime));

        equip.Go(fight, static job => job.Ready);
        fight.Go(equip, static job => !job.Ready);
        fight.Go(escape, static job => job.burning);
        escape.Go(fight, static job => job.Ready && !job.burning);
        advance.Go(fight, on: StateTrigger.Succeeded);
        hold.Go(advance, static job => job.Ready && job.Stalled);
        hold.Go(approach, static job => job.Ready && !job.InRange);
        approach.Go(advance, static job => job.Ready && job.Stalled);
        approach.Go(hold, static job => job.Ready && job.Close);
        return plan;
    }

    public override void Update(float deltaTime)
    {
        base.Update(deltaTime);
        glance -= deltaTime;
        if (glance > 0f)
        {
            return;
        }

        glance = GlanceSeconds;
        if (Freed() && Search(this) is { TargetItem: null })
        {
            RemoveSubObjective(ref Search(this));
        }
    }

    protected override void Act(float deltaTime)
    {
        if (character.CurrentHull == null)
        {
            Abandon = true;
            return;
        }

        fire = room.FireSources.Where(source => !source.Removed).MinBy(source => Vector2.DistanceSquared(Edge(source), character.WorldPosition));
        if (fire == null)
        {
            return;
        }

        bottle = character.Inventory.FindItemByTag(Tags.FireExtinguisher);
        nozzle = bottle is { Condition: > 0f } && character.HasEquippedItem(bottle) ? bottle.GetComponent<RepairTool>() : null;
        edge = Edge(fire);
        distance = Vector2.Distance(edge, character.WorldPosition);
        burning = CrewSenses.Scorching(character) != null;
        seen = character.CanSeeTarget(room);
        if (run.Tick(deltaTime) != StateStatus.Running)
        {
            Abandon = true;
        }
    }

    public override void Reset()
    {
        base.Reset();
        run.Reset();
        spares.Clear();
        path = null;
        glance = 0f;
        lost = false;
        sway = 0f;
        smallest = float.MaxValue;
        stalled = 0f;
    }

    private Vector2 Edge(FireSource source) =>
        new(Math.Clamp(character.WorldPosition.X, source.WorldPosition.X, source.WorldPosition.X + source.Size.X), source.WorldPosition.Y);

    private StateStatus Equip(float deltaTime)
    {
        base.Act(deltaTime);
        return StateStatus.Running;
    }

    private bool Freed()
    {
        bool freed = false;
        foreach (Item item in Item.ItemList)
        {
            if (!item.HasTag(Tags.FireExtinguisher))
            {
                continue;
            }

            if (item.Condition > 0f && item.Submarine == character.Submarine && !character.IsItemTakenBySomeoneElse(item))
            {
                freed |= spares.Add(item);
            }
            else
            {
                spares.Remove(item);
            }
        }

        return freed;
    }

    private StateStatus Spray(float deltaTime)
    {
        if (!Ready || !InRange)
        {
            return StateStatus.Running;
        }

        sway += deltaTime * 10f;
        character.CursorPosition = ConvertUnits.ToDisplayUnits(Submarine.GetRelativeSimPositionFromWorldPosition(edge, character.Submarine, room.Submarine)) +
            VectorExtensions.Forward(bottle!.body.TransformedRotation + MathF.Sin(sway) / 2f, distance / 2f);
        if (bottle.RequireAimToUse)
        {
            character.SetInput(InputType.Aim, false, true);
        }

        character.SetInput(bottle.IsShootable ? InputType.Shoot : InputType.Use, false, true);
        nozzle!.Use(deltaTime, character);
        objectiveManager.CurrentObjective.ForceWalkTemporarily = !burning;

        float size = room.FireSources.Sum(source => source.Size.X);
        stalled = size < smallest ? 0f : stalled + deltaTime;
        smallest = MathF.Min(smallest, size);
        return StateStatus.Running;
    }

    private StateStatus Escape(float deltaTime)
    {
        SteeringManager.Reset();
        if (ClearGround(character.CurrentHull) is not { } refuge)
        {
            return StateStatus.Failed;
        }

        Walk(refuge, deltaTime);
        return StateStatus.Running;
    }

    private StateStatus Hold()
    {
        SteeringManager.Reset();
        return StateStatus.Running;
    }

    private StateStatus Advance(float deltaTime)
    {
        if (ClearGround(room) is not { } ground)
        {
            return StateStatus.Failed;
        }

        if (character.CurrentHull == room && MathF.Abs(ground - character.WorldPosition.X) < Clearance)
        {
            stalled = 0f;
            smallest = float.MaxValue;
            return StateStatus.Succeeded;
        }

        return Travel(new Vector2(ground, edge.Y), Clearance, deltaTime);
    }

    private StateStatus Approach(float deltaTime) => Ready ? Travel(edge, nozzle!.Range * Reach, deltaTime) : StateStatus.Running;

    private StateStatus Travel(Vector2 stand, float near, float deltaTime)
    {
        if (character.CurrentHull == room && MathF.Abs(stand.Y - character.WorldPosition.Y) < Drift)
        {
            DropPath();
            SteeringManager.Reset();
            Walk(stand.X, deltaTime);
            return StateStatus.Running;
        }

        if (path != null && Vector2.Distance(path.Target.WorldPosition, stand) > Drift)
        {
            DropPath();
        }

        TryAddSubObjective(ref path, () => new AIObjectiveGoTo(new OrderTarget(stand, room), character, objectiveManager, minimumCloseEnoughDistance: near)
        {
            SpeakIfFails = false,
            requiredCondition = () => character.CanSeeTarget(room)
        },
        onAbandon: () => lost = true,
        onCompleted: DropPath);
        return lost ? StateStatus.Failed : StateStatus.Running;
    }

    private void Walk(float to, float deltaTime) =>
        SteeringManager.SteeringManual(deltaTime, new Vector2(MathF.Sign(to - character.WorldPosition.X), 0f));

    private void DropPath() => RemoveSubObjective(ref path);

    private float? ClearGround(Hull hull)
    {
        float left = fire!.WorldPosition.X - fire.DamageRange - Clearance;
        float right = fire.WorldPosition.X + fire.Size.X + fire.DamageRange + Clearance;
        bool leftOpen = left > hull.WorldRect.X;
        bool rightOpen = right < hull.WorldRect.Right;
        float at = character.WorldPosition.X;
        return !leftOpen && !rightOpen ? null : !rightOpen || leftOpen && at - left < right - at ? left : right;
    }
}
