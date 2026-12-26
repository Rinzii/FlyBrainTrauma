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
    private const float GrudgeSeconds = 5f;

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
    private bool fireman;
    private CrewGoal? current;
    private bool interacting;
    private float sightTimer;
    private float retryTimer;
    private float visitTime;
    private Character? assailant;
    private float grudge;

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
    public string? Setback { get; private set; }
    public bool Navigating => !interacting && objective != null && !Failed && !Finished;
    public bool Acting => interacting && !Failed && !Finished;
    public bool Dousing => Acting && current is { Task: CrewTask.Fire } && CrewAction.CanDouse(Character);
    public bool RunningErrand => Acting && objective?.CurrentSubObjective is AIObjectiveGetItem or AIObjectiveContainItem or AIObjectiveGoTo;
    public Item? ServicedReactor => Acting && current is { ReactorWork: true, Target: Item station } &&
        objective is AIObjectiveOperateItem operation && operation.GetActiveObjective() != operation ? station : null;

    public Character? Attacker => grudge > 0f ? assailant : null;
    public bool Embattled => current is { Watching: false, Task: CrewTask.Combat or CrewTask.Defend or CrewTask.Retreat };
    public Item? Gun => current is { Task: CrewTask.Defend, Target: Item station } ? station : null;
    public Character? Quarry => current is { Task: CrewTask.Combat, Target: Character foe } ? foe : null;
    public Hull? Refuge => current is { Task: CrewTask.Retreat, Target: Hull room } ? room : null;
    public bool Crew => OnBoard && Character.IsOnPlayerTeam;

    public bool Away(CrewGoal goal) => goal.Task == CrewTask.Combat
        ? Acting && objective?.CurrentSubObjective is AIObjectiveGetItem or AIObjectiveContainItem : RunningErrand;

    public float Show => interacting && !Failed && objective is Leisure act ? act.Show : 0f;
    public bool Asleep => interacting && !Failed && objective is Leisure { Asleep: true };
    public Savor? Savor => interacting && !Failed && objective is Leisure { Savor: var savor } && !RunningErrand && savor != default ? savor : null;

    public bool Carrying(AIObjective duty) => Acting && objective == duty;

    public AIObjective? Issued(Order order)
    {
        foreach (Order issued in ObjectiveManager.CurrentOrders)
        {
            if (CrewGoal.SameOrder(issued, order))
            {
                return issued.Objective;
            }
        }

        return null;
    }

    public string? Activity => current is { Visit: true } goal && Acting ? goal.Task.ToString() :
        objective?.GetActiveObjective() is { } active ? (active == objective ? activity.Value : active.Identifier.Value) : null;

    public bool Regional { get; private init; }
    public bool OnBoard => !Regional && Character.CurrentHull != null;

    public bool Ashore => Crew && Scene.Port is { } port && Character.CurrentHull.Submarine == port;

    public bool Reaches(Submarine place) => place == Character.Submarine ||
        Crew && Scene.Port is { } port && (place == Submarine.MainSub || place == port && (Ashore || Scene.Leisure)) &&
        (Ashore || Character.Submarine == Submarine.MainSub);

    private bool Interior(PathNode node) => !OnBoard ||
        node.Waypoint.CurrentHull is { } room && Reaches(room.Submarine) &&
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
        (!goal.Visit && Acting && goal.Matches(current)) || CrewAction.InReach(Character, goal);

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
            current = next;
            return;
        }

        Stop();
        current = next;
        interacting = interact;
        PassBottle(next.Task);
        Prop.FreeHands(Character, next.Thing as Item, keepBig: Ashore && !next.Urgent);

        if (interact && next.Visit)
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

    private void PassBottle(CrewTask task)
    {
        if (task is CrewTask.Retreat or CrewTask.Safety or CrewTask.Oxygen or CrewTask.DivingGear or CrewTask.Combat or CrewTask.Respond)
        {
            return;
        }

        bool done = fireman && task != CrewTask.Fire;
        fireman = task == CrewTask.Fire;
        if (!done || Character.Inventory?.FindItemByTag(Tags.FireExtinguisher) is not { } bottle)
        {
            return;
        }

        Scene.Leftovers.Add(bottle);
        if (Scene.Burning.Count > 0)
        {
            bottle.Drop(Character);
        }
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
            CrewTask.Repair or CrewTask.Prune => "repairsystems",
            CrewTask.Rescue => "rescue",
            CrewTask.Combat => "combat",
            CrewTask.Safety or CrewTask.Retreat => "find safety",
            CrewTask.Defend => "operateweapons",
            CrewTask.Drain => "pumpwater",
            CrewTask.Reload => "loaditems",
            CrewTask.Tidy => "cleanupitems",
            CrewTask.Oxygen or CrewTask.DivingGear => "find diving gear",
            CrewTask.Operate when current.Value.Sailing => "steer",
            CrewTask.Operate when current.Value.Target is Item item && item.GetComponent<PowerContainer>() != null => "setchargepct",
            CrewTask.Operate or CrewTask.Shutdown => "operatereactor",
            CrewTask.Fetch => "getitem",
            CrewTask.Follow => "follow",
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

    public bool OffCourse => objective is Helm { Lost: true };

    public static void Announce(Character character)
    {
        if (character.AIController is HumanAIController human && !character.Removed && !character.IsPlayer && !character.IsDead &&
            GameMain.GameSession is { IsRunning: true, RoundEnding: false })
        {
            GameLink.Announce(human);
        }
    }

    public void Settle()
    {
        if (Acting && current is { } duty && !Away(duty) && CrewSenses.Settled((AICharacter)Character, this, duty))
        {
            Steering = Vector2.Zero;
            Finished = true;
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
        bool reloading = current is { Task: CrewTask.Reload };
        if (!keepGoal)
        {
            current = null;
        }

        interacting = false;
        visitTime = 0f;
        Failed = false;
        Finished = false;
        Failure = null;
        Setback = null;

        AIObjective? previous = objective;
        objective = null;
        filtered.Clear();
        SetCurrent(ObjectiveManager, null);

        if (Character.Removed || Character.IsPlayer || Character.AIController != this)
        {
            return;
        }

        previous?.OnDeselected();
        if (previous is AIObjectiveCleanupItem tidying)
        {
            tidying.DropTarget();
        }
        else if (reloading && previous is AIObjectiveContainItem { ItemToContain: { Removed: false } shell } && Character.HasEquippedItem(shell))
        {
            shell.Drop(Character);
        }
        else if (hadGoal && CrewSenses.Frail((AICharacter)Character) && CrewSenses.Scorching(Character) == null &&
            Character.Inventory?.FindItemByTag(Tags.FireExtinguisher) is { } bottle && Character.HasEquippedItem(bottle))
        {
            bottle.Drop(Character);
        }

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
        grudge = MathF.Max(0f, grudge - deltaTime);

        if (current is { CanResume: false } pursuit && !Away(pursuit) &&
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

        if (Acting && current is { Visit: true } visit)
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

        return AIObjectiveGoTo.GetTargetHull(target) is { } room && (room.Submarine == Character.CurrentHull.Submarine ||
            Reaches(room.Submarine) && (target is not Item || room.Submarine == Submarine.MainSub));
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
            if (current is { Task: CrewTask.Errand })
            {
                active.SortSubObjectives();
            }
        }

        retryTimer -= deltaTime;
        if (retryTimer <= 0f)
        {
            retryTimer = 30f;
            UnreachableHulls.Clear();
            IgnoredItems.Clear();
        }

        UnsafeHulls.Clear();
        if (current is { Spare: true } && Character.CurrentHull is { } here && !Scene.Avoids(here))
        {
            UnsafeHulls.UnionWith(Scene.Shunned);
            UnsafeHulls.UnionWith(Scene.Warned.Keys);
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
            active.TryComplete(deltaTime);
        }

        Failed = !active.CanBeCompleted || !active.IsAllowed;
        Setback = Failed && active is IStaged staged ? $"in {staged.Stage}" : null;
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

        AIObjective moving = current is { Task: CrewTask.Combat } ? active.GetActiveObjective() : active;
        bool hurry = moving.ForceRun || current is { Task: CrewTask.Combat or CrewTask.Retreat };
        bool fleeing = current is { Task: CrewTask.Retreat } && CrewSenses.Scorching(Character) != null;
        bool run = Character.CanRun && (fleeing || (moving is AIObjectiveGoTo goTo ? goTo.ShouldRun(hurry) : hurry && !moving.ForceWalk));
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
        if (attacker != null && attacker != Character && attackResult.Damage > 0f)
        {
            assailant = attacker;
            grudge = GrudgeSeconds;
        }
    }

    public override void OnHealed(Character healer, float healAmount)
    {
    }
}
