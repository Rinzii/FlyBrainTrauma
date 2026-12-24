using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace FlyBrainTrauma;

internal sealed class FlyCrewController : HumanAIController
{
    private const float SmallestStep = 0.1f;

    private sealed class StatusIcon(Character bot, AIObjectiveManager manager) : AIObjective(bot, manager, 1f)
    {
        public override Identifier Identifier { get; set; } = "idle".ToIdentifier();
        protected override bool CheckObjectiveState() => false;
        protected override void Act(float deltaTime) { }
    }

    private readonly StatusIcon icon;
    private Identifier shown;
    private AIObjective? shownOrder;
    private Entity? shownStation;
    private Identifier shownOption;
    private Identifier activity;
    private readonly Func<float> walk;
    private readonly CrewIndex index;
    public CrewScene Scene { get; private set; }
    private readonly IDictionary safety;
    private readonly HashSet<AIObjectiveGetItem> filtered = new();
    private AIObjective? objective;
    private CrewGoal? current;
    private bool interacting;
    private float sightTimer;
    private float retryTimer;
    private float visitTime;

    private FlyCrewController(AICharacter bot, Func<float> walk, CrewIndex index) : base(bot)
    {
        icon = new StatusIcon(bot, ObjectiveManager);
        this.walk = walk;
        this.index = index;
        Scene = new CrewScene(bot, index);
        steeringManager = PathSteering;
        safety = (IDictionary)typeof(HumanAIController).GetField("knownHulls", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(this)!;
    }

    public bool Failed { get; private set; }
    public bool Finished { get; private set; }
    public string? Failure { get; private set; }
    public bool Navigating => !interacting && objective != null && !Failed && !Finished;
    public bool Acting => interacting && !Failed && !Finished;
    public bool RunningErrand => Acting && objective?.CurrentSubObjective is AIObjectiveGetItem or AIObjectiveContainItem or AIObjectiveGoTo;
    public Item? ServicedReactor => Acting && current is { ReactorWork: true, Target: Item station } &&
        objective is AIObjectiveOperateItem operation && operation.GetActiveObjective() != operation ? station : null;

    public string? Activity => current is { Idle: true } goal && Acting ? goal.Task.ToString() :
        objective?.GetActiveObjective() is { } active ? (active == objective ? activity.Value : active.Identifier.Value) : null;

    public bool Regional { get; private init; }
    public bool OnBoard => !Regional && Character.CurrentHull != null;

    private bool Interior(PathNode node) => !OnBoard ||
        node.Waypoint.CurrentHull is { } room && room.Submarine == Character.CurrentHull.Submarine &&
        node.Waypoint.ConnectedGap is not { IsRoomToRoom: false, ConnectedDoor: not null };

    private void KeepAboard()
    {
        var finder = PathSteering.PathFinder;
        var single = finder.GetSingleNodePenalty;
        var edge = finder.GetNodePenalty;
        finder.GetSingleNodePenalty = node => Interior(node) ? single(node) : null;
        finder.GetNodePenalty = (from, to) => Interior(to) ? edge(from, to) : null;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_ShipCommandManager")]
    private static extern void SetShipCommand(HumanAIController controller, ShipCommandManager manager);

    public static FlyCrewController For(AICharacter bot, Func<float> walk, CrewIndex index, bool regional)
    {
        // The base constructor subscribes to OnDeath. Restoring the delegate keeps the bot to its original handlers.
        Character.OnDeathHandler handlers = bot.OnDeath;
        try
        {
            var controller = new FlyCrewController(bot, walk, index) { Regional = regional };
            if (!regional)
            {
                controller.KeepAboard();
            }
            else if (bot.AIController is HumanAIController { ShipCommandManager: { } command })
            {
                SetShipCommand(controller, command);
            }

            return controller;
        }
        finally
        {
            bot.OnDeath = handlers;
        }
    }

    public bool InReach(CrewGoal goal) =>
        (!goal.Idle && Acting && goal.Matches(current)) || CrewAction.InReach(Character, goal);

    public bool ClaimedByCrewmate(CrewGoal goal) => Scene.Occupied(goal);

    public void Drive(CrewGoal? goal, bool acting)
    {
        if (goal is not { } next)
        {
            Stop();
            return;
        }

        bool inReach = InReach(next);
        bool interact = inReach && acting && next.Task is not (CrewTask.Follow or CrewTask.Wait);
        bool navigate = !inReach;
        if (next.Matches(current) && interact == Acting && navigate == Navigating)
        {
            return;
        }

        Stop();
        current = next;
        interacting = interact;

        if (interact && next.Idle)
        {
            visitTime = next.Task == CrewTask.Socialize ? 4f : 1.5f;
            return;
        }
        else if (interact)
        {
            objective = CrewAction.Start(Character, ObjectiveManager, next);
        }
        else if (navigate)
        {
            objective = CrewAction.Navigate(Character, ObjectiveManager, next);
        }
        else
        {
            return;
        }

        if (objective is null || !objective.CanBeCompleted || !objective.IsAllowed)
        {
            Failed = true;
            return;
        }

        if (objective is AIObjectiveOperateItem { Component: Reactor reactor } operation && operation.Option == "powerup")
        {
            index.ReactorOperators[reactor.Item] = Character;
        }

        activity = objective.Identifier;
        SetCurrent(ObjectiveManager, objective);
        objective.OnSelected();
    }

    public void ClearHistory()
    {
        Scene = new CrewScene((AICharacter)Character, index);
        sightTimer = 0f;
        retryTimer = 0f;
        safety.Clear();
        UnsafeHulls.Clear();
        UnreachableHulls.Clear();
        IgnoredItems.Clear();
        SetVisible(this, Array.Empty<Hull>());
        Stop(reset: true);
        Sync();
    }

    public void Sync()
    {
        if (Character.Removed || Character.IsPlayer || Character.AIController != this)
        {
            return;
        }

        var active = objective ?? icon;
        var label = current?.Order?.Identifier ?? (current?.Task switch
        {
            CrewTask.Fire => "extinguishfires",
            CrewTask.Leak => "fixleaks",
            CrewTask.Repair when current.Value.Target is Item item && CrewSenses.Requires(item, "mechanical") => "repairmechanical",
            CrewTask.Repair when current.Value.Target is Item item && CrewSenses.Requires(item, "electrical") => "repairelectrical",
            CrewTask.Repair => "repairsystems",
            CrewTask.Rescue => "rescue",
            CrewTask.Combat => "combat",
            CrewTask.Safety => "find safety",
            CrewTask.Oxygen or CrewTask.DivingGear => "find diving gear",
            CrewTask.Operate or CrewTask.Shutdown => "operatereactor",
            CrewTask.Fetch => "getitem",
            _ => "idle"
        }).ToIdentifier();

        AIObjective? order = null;
        if (current?.Order is { } request)
        {
            foreach (Order issued in ObjectiveManager.CurrentOrders)
            {
                if (issued.MatchesOrder(request) && issued.TargetEntity == request.TargetEntity)
                {
                    order = issued.Objective;
                    break;
                }
            }
        }

        active.Identifier = label;
        SetCurrent(ObjectiveManager, active);
        SetOrderObjective(ObjectiveManager, order);
        var station = (active as AIObjectiveOperateItem)?.OperateTarget;
        if (label == shown && order == shownOrder && active.Option == shownOption && station == shownStation)
        {
            return;
        }

        shown = label;
        shownOrder = order;
        shownOption = active.Option;
        shownStation = station;
        Announce(Character);
    }

    public static void Announce(Character character)
    {
        if (GameMain.Server?.EntityEventManager is { } events && character.AIController is HumanAIController human &&
            !character.Removed && !character.IsPlayer && !character.IsDead && GameMain.GameSession is { IsRunning: true, RoundEnding: false })
        {
            var type = human.ObjectiveManager.GetCurrentOrderInfo() == null
                ? AIObjectiveManager.ObjectiveType.Objective : AIObjectiveManager.ObjectiveType.Order;
            events.CreateEvent(character, new Character.ObjectiveManagerStateEventData(type));
        }
    }

    private void Stop(bool keepGoal = false, bool reset = false)
    {
        if (current is null && !reset)
        {
            return;
        }

        if (objective is AIObjectiveOperateItem { Component: Reactor reactor } &&
            index.ReactorOperators.TryGetValue(reactor.Item, out var engineer) && engineer == Character)
        {
            index.ReactorOperators.Remove(reactor.Item);
        }

        bool hadGoal = current.HasValue;
        if (!keepGoal)
        {
            current = null;
        }

        interacting = false;
        visitTime = 0f;
        Failed = false;
        Finished = false;
        Failure = null;

        AIObjective? previous = objective;
        objective = null;
        filtered.Clear();
        SetCurrent(ObjectiveManager, null);

        if (Character.Removed || Character.IsPlayer || Character.AIController != this)
        {
            return;
        }

        previous?.OnDeselected();

        if (hadGoal && Character.SelectedItem is { Removed: false } item)
        {
            foreach (var repair in item.Repairables)
            {
                if (repair.CurrentFixer == Character)
                {
                    repair.StopRepairing(Character);
                }
            }

            Character.SelectedItem = null;
        }

        if (hadGoal)
        {
            Character.DeselectCharacter();
            if (!Character.IsClimbing)
            {
                Character.ReleaseSecondaryItem();
            }
            else if (!reset && CrewAction.CanDismount(Character))
            {
                Character.StopClimbing();
            }
        }

        Character.ClearInputs();
        Character.AnimController.IgnorePlatforms = false;
        Steering = Vector2.Zero;
        PathSteering.Reset();
        PathSteering.ResetPath();
        ResetAITarget();
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_CurrentObjective")]
    private static extern void SetCurrent(AIObjectiveManager manager, AIObjective? objective);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_CurrentOrder")]
    private static extern void SetOrderObjective(AIObjectiveManager manager, AIObjective? order);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_VisibleHulls")]
    private static extern void SetVisible(AIController controller, IEnumerable<Hull> hulls);

    public override void Reset()
    {
        Stop();
        ResetAITarget();
    }

    public override void Update(float deltaTime)
    {
        AnimController body = Character.AnimController;
        Character.ClearInputs();
        body.IgnorePlatforms = false;

        if (current is { CanResume: false } pursuit &&
            !CrewSenses.Perceived((AICharacter)Character, pursuit))
        {
            Stop();
            return;
        }

        if (OnBoard && current is { } held && (held.Task == CrewTask.Safety || !Aboard(held.Target)))
        {
            Stop();
            return;
        }

        if (Acting && current is { Idle: true } visit)
        {
            Steering = Vector2.Zero;
            FaceTarget(visit.Target);
            visitTime -= deltaTime;
            Finished = visitTime <= 0f;
            return;
        }

        if (objective is { } active && !Failed && !Finished)
        {
            try
            {
                ServerCost.Begin(interacting ? MeterField.Action : MeterField.Navigate);
                var period = interacting ? MeterField.Action : MeterField.Navigate;
                TickObjective(deltaTime, body, active);
                ServerCost.End(period);
            }
            catch (Exception error)
            {
                Failed = true;
                Failure = error.ToString();
                Steering = Vector2.Zero;
                Character.ClearInputs();
            }

            return;
        }

        float side = current is null && !OnBoard ? walk() : 0f;
        body.TargetMovement = Character.ApplyMovementLimits(new Vector2(side, 0f), body.GetCurrentSpeed(Character.CanRun));

        if (!body.InWater && MathF.Abs(side) > SmallestStep)
        {
            body.TargetDir = side > 0f ? Direction.Right : Direction.Left;
        }
    }

    public bool Aboard(ISpatialEntity target)
    {
        if (target is Gap gap)
        {
            return gap.Submarine == Character.CurrentHull.Submarine;
        }

        if (target is Item item && item.GetRootInventoryOwner() is { } owner)
        {
            target = owner;
        }

        return AIObjectiveGoTo.GetTargetHull(target) is { } room && room.Submarine == Character.CurrentHull.Submarine;
    }

    private bool InteriorWork(AIObjective active)
    {
        bool urgent = current is { Urgent: true };
        switch (active)
        {
            case AIObjectiveFindSafety:
                return false;
            case AIObjectiveGoTo route:
                if (!Aboard(route.Target))
                {
                    return false;
                }

                route.AllowGoingOutside = false;
                route.IsFindDivingGearSubObjective |= urgent;
                break;
            case AIObjectiveGetItem fetch:
                if (filtered.Add(fetch))
                {
                    var previous = fetch.ItemFilter;
                    fetch.ItemFilter = item => (!OnBoard || Aboard(item)) && (previous?.Invoke(item) ?? true);
                }

                fetch.AllowDangerousPressure |= urgent;
                if (fetch.TargetItem is { } target && !Aboard(target))
                {
                    return false;
                }

                break;
        }

        foreach (var child in active.SubObjectives)
        {
            if (!InteriorWork(child))
            {
                return false;
            }
        }

        return true;
    }

    private void TickObjective(float deltaTime, AnimController body, AIObjective active)
    {
        sightTimer -= deltaTime;
        if (sightTimer <= 0f)
        {
            sightTimer = 0.5f;
            safety.Clear();
            SetVisible(this, Character.CurrentHull is { } room ? new[] { room } : Array.Empty<Hull>());
            UnsafeHulls.RemoveWhere(hull => hull.Removed || hull == Character.CurrentHull);
        }

        retryTimer -= deltaTime;
        if (retryTimer <= 0f)
        {
            retryTimer = 30f;
            UnreachableHulls.Clear();
            IgnoredItems.Clear();
        }

        SetCurrent(ObjectiveManager, active);
        active.ForceWalkTemporarily = false;
        active.Update(deltaTime);
        if (OnBoard && !InteriorWork(active))
        {
            Stop(keepGoal: true);
            Failed = true;
            return;
        }

        if (OnBoard && PathSteering.CurrentPath is { HasOutdoorsNodes: true })
        {
            PathSteering.Reset();
            PathSteering.ResetPath();
        }

        if (active.CanBeCompleted && active.IsAllowed)
        {
            if (active is AIObjectiveOperateItem operation && current is { ReactorWork: true })
            {
                CrewAction.Refuel(Character, ObjectiveManager, operation);
            }

            active.TryComplete(deltaTime);
        }

        Failed = !active.CanBeCompleted || !active.IsAllowed;
        if (Failed || active.IsCompleted)
        {
            Steering = Vector2.Zero;
            if (!Failed && !interacting)
            {
                Stop(keepGoal: true);
            }
            else
            {
                Finished = !Failed;
            }

            return;
        }

        bool run = Character.CanRun && (active is AIObjectiveGoTo goTo ? goTo.ShouldRun(active.ForceRun) : active.ForceRun && !active.ForceWalk);
        float speed = body.GetCurrentSpeed(run);
        PathSteering.Update(speed);

        Vector2 move = body.TargetMovement;
        body.IgnorePlatforms = move.Y < -0.5f && -move.Y > MathF.Abs(move.X);
        if (PathSteering.CurrentPath?.CurrentNode is { } node && node.SimPosition.Y < body.GetColliderBottom().Y)
        {
            body.IgnorePlatforms = MathF.Abs(node.SimPosition.Y - Character.SimPosition.Y) < body.ImpactTolerance / 2f;
        }

        if (Character.IsClimbing && PathSteering.IsNextLadderSameAsCurrent)
        {
            move = new Vector2(0f, MathF.Sign(move.Y));
        }

        if (!body.InWater)
        {
            move.Y = Math.Clamp(move.Y, -1f, 1f);
        }

        if (OnBoard && Gap.FindAdjacent(Character.CurrentHull.ConnectedGaps, Character.WorldPosition, 40f) is { } opening)
        {
            Vector2 outward = opening.WorldPosition - Character.CurrentHull.WorldPosition;
            if (opening.IsHorizontal && move.X * outward.X > 0f)
            {
                move.X = 0f;
            }
            else if (!opening.IsHorizontal && move.Y * outward.Y > 0f)
            {
                move.Y = 0f;
                body.IgnorePlatforms = false;
            }
        }

        bool aiming = Character.IsKeyDown(InputType.Aim);
        if (aiming)
        {
            Character.SelectedItem?.SecondaryUse(deltaTime, Character);
        }

        float facing = aiming ? Character.CursorPosition.X - Character.Position.X : move.X;
        if ((aiming || AutoFaceMovement && !body.InWater) && MathF.Abs(facing) > (aiming ? 10f : SmallestStep))
        {
            body.TargetDir = facing > 0f ? Direction.Right : Direction.Left;
        }

        AutoFaceMovement = true;
        body.TargetMovement = Character.ApplyMovementLimits(move, speed);
    }

    public override void OnAttacked(Character attacker, AttackResult attackResult)
    {
    }

    public override void OnHealed(Character healer, float healAmount)
    {
    }
}
