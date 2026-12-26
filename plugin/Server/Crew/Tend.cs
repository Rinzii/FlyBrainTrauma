using System.Linq;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;

namespace FlyBrainTrauma;

internal sealed class Tend : AIObjectiveOperateItem, IStaged
{
    private const float SteadySeconds = 4f;
    private const float WatchSeconds = 40f;
    private const float CrowdedSeconds = 5f;
    private const float FeedSeconds = 1f;
    private const float SearchSeconds = 120f;
    private const float LowPercent = 10f;
    private const float SteadyHand = 0.4f;
    private static readonly StateTree<Tend> Plan = Draw();

    private readonly Reactor reactor;
    private readonly StateTree<Tend>.Run run;
    private readonly float patience;
    private AIObjectiveContainItem? load;
    private Stow? stow;
    private AIObjectiveGoTo? approach;
    private Item? spare;
    private bool finished;
    private bool empty;
    private bool full;
    private float crowded;
    private float fed;
    private float steady;

    public Tend(Character bot, Reactor reactor, AIObjectiveManager manager, Order? order, bool watching)
        : base(reactor, bot, manager, "powerup".ToIdentifier(), requireEquip: false)
    {
        this.reactor = reactor;
        patience = watching ? WatchSeconds : SteadySeconds;
        Override = order?.OrderGiver is { IsCommanding: true };
        Repeat = order != null;
        run = new StateTree<Tend>.Run(Plan, this);
    }

    public string Stage =>
        $"{(run.Ended.Length == 0 ? run.Path : run.Ended)} for {run.Elapsed:0.0} s, {Output(reactor):0}% of {Demand(reactor):0}% wanted, {reactor.Temperature:0}% hot";

    private bool Hot => reactor.Temperature > PowerPlan.Hot && Fuel(reactor) > 0f;
    private bool InControl => reactor.PowerOn && reactor.LastAIUser == character && !reactor.CurrentlyControlledBySignals && Skilled(character, reactor);
    private bool NeedsRod => !empty && fed <= 0f && !Hot && Hungry(reactor);
    private bool HasSpare => spare != null && (!Hot || !InControl || spare.ParentInventory != reactor.Item.OwnInventory);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "prevAvailableFuel")]
    private static extern ref float Supply(ReactorBase reactor);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetMaxOutput")]
    private static extern float Capacity(ReactorBase reactor);

    public static float Fuel(Reactor reactor) => Supply(reactor);
    public static float Demand(Reactor reactor) => Share(reactor, reactor.Load);
    public static float Output(Reactor reactor) => Share(reactor, -reactor.CurrPowerConsumption);
    public static float Share(Reactor reactor, float power) => Capacity(reactor) is > 0f and var most ? power / most * 100f : 0f;
    public static bool Skilled(Character bot, Reactor reactor) => reactor.DegreeOfSuccess(bot) >= SteadyHand;

    public static bool Drained(Item station) => !station.ContainedItems.Any(rod => IsRod(rod) && rod.ConditionPercentage >= LowPercent);

    public static bool Hungry(Reactor reactor) => HasRoom(reactor) &&
        (Drained(reactor.Item) || reactor.PowerOn && PowerPlan.WantsRod(Demand(reactor), Fuel(reactor)));

    private static bool IsRod(Item item) => item.HasTag(Tags.ReactorFuel) && item.Condition > 0f;
    private static bool HasRoom(Reactor reactor) => reactor.Item.OwnInventory is { } chamber && chamber.AllItems.Count() < chamber.Capacity;

    private static StateTree<Tend> Draw()
    {
        var plan = new StateTree<Tend>("tend");
        var unload = plan.Root.Add("put a rod away", static job => job.HasSpare, tick: static (job, _) => job.Unload(), exit: static job => job.stow = null);
        var refuel = plan.Root.Add("add a rod", static job => job.NeedsRod, tick: static (job, _) => job.Refuel(), exit: static job => job.load = null);
        var balance = plan.Root.Add("balance", tick: static (job, deltaTime) => job.Balance(deltaTime));

        unload.Go(plan.Root, on: StateTrigger.Succeeded);
        refuel.Go(plan.Root, on: StateTrigger.Succeeded);
        balance.Go(plan.Root, static job => job.HasSpare || job.NeedsRod);
        return plan;
    }

    protected override bool CheckObjectiveState() => base.CheckObjectiveState() || !Repeat && steady >= patience;

    protected override void Act(float deltaTime)
    {
        fed -= deltaTime;
        crowded = reactor.TooMuchFuel() ? crowded + deltaTime : 0f;
        spare ??= Surplus();
        if (run.Tick(deltaTime) != StateStatus.Running)
        {
            Abandon = true;
        }
    }

    public override void OnDeselected()
    {
        base.OnDeselected();
        if (spare is { Removed: false } && spare.ParentInventory == character.Inventory && character.AIController is FlyCrewController crew)
        {
            crew.Scene.Leftovers.Add(spare);
        }
    }

    public override void Reset()
    {
        base.Reset();
        run.Reset();
        spare = null;
        finished = false;
        empty = false;
        full = false;
        crowded = 0f;
        fed = 0f;
        steady = 0f;
    }

    private Item? Surplus()
    {
        if (full)
        {
            return null;
        }

        Item? weakest = null;
        int rods = 0;
        foreach (Item rod in reactor.Item.ContainedItems)
        {
            if (!rod.HasTag(Tags.ReactorFuel))
            {
                continue;
            }

            if (rod.Condition <= 0f)
            {
                return rod;
            }

            ++rods;
            if (weakest == null || rod.ConditionPercentage < weakest.ConditionPercentage)
            {
                weakest = rod;
            }
        }

        bool heavy = crowded >= CrowdedSeconds && PowerPlan.SparesRod(Demand(reactor), Fuel(reactor), Fuel(reactor) / rods);
        return heavy || !HasRoom(reactor) && Drained(reactor.Item) ? weakest : null;
    }

    private bool AtConsole()
    {
        if (character.CanInteractWith(reactor.Item, out _, checkLinked: false))
        {
            RemoveSubObjective(ref approach);
            return true;
        }

        TryAddSubObjective(ref approach, () => new AIObjectiveGoTo(reactor.Item, character, objectiveManager)
        {
            requiredCondition = () => character.CanInteractWith(reactor.Item, out _, checkLinked: false)
        }, onCompleted: () => RemoveSubObjective(ref approach), onAbandon: () => Abandon = true);
        return false;
    }

    private StateStatus Unload()
    {
        if (finished || spare is null or { Removed: true })
        {
            finished = false;
            spare = null;
            crowded = 0f;
            return StateStatus.Succeeded;
        }

        if (spare.ParentInventory == reactor.Item.OwnInventory)
        {
            if (!AtConsole())
            {
                return StateStatus.Running;
            }

            if (!HumanAIController.TakeItem(spare, character.Inventory, equip: false, dropOtherIfCannotMove: false))
            {
                full = true;
                spare = null;
                return StateStatus.Succeeded;
            }
        }

        TryAddSubObjective(ref stow, () => new Stow(character, spare, objectiveManager), onCompleted: () => finished = true, onAbandon: () => finished = true);
        return StateStatus.Running;
    }

    private StateStatus Refuel()
    {
        if (finished || reactor.Item.GetComponent<ItemContainer>() is not { } chamber)
        {
            finished = false;
            fed = FeedSeconds;
            return StateStatus.Succeeded;
        }

        float least = reactor.Item.ContainedItems.Any(IsRod) ? LowPercent : 1f;
        TryAddSubObjective(ref load, () => new AIObjectiveContainItem(character, Tags.ReactorFuel, chamber, objectiveManager)
        {
            checkInventory = false,
            Equip = true,
            RemoveEmpty = false,
            ConditionLevel = least,
            ItemCount = reactor.Item.ContainedItems.Count(rod => IsRod(rod) && rod.ConditionPercentage >= least) + 1,
            GetItemFetchPriority = rod => rod.Container?.GetComponent<ReactorBase>() == null ? rod.ConditionPercentage / 100f : 0f
        }, onCompleted: () => finished = true, onAbandon: () =>
        {
            finished = true;
            empty = true;
            if (character.AIController is FlyCrewController crew)
            {
                crew.Scene.RodsGoneUntil = Timing.TotalTime + SearchSeconds;
            }
        });
        return StateStatus.Running;
    }

    private StateStatus Balance(float deltaTime)
    {
        if (!reactor.TooMuchFuel() || full)
        {
            base.Act(deltaTime);
        }
        else if (AtConsole() && !reactor.PowerOn)
        {
            reactor.PowerOn = true;
            reactor.AutoTemp = true;
            GameLink.Sync(reactor);
        }

        float demand = Demand(reactor);
        float fuel = Fuel(reactor);
        if (InControl)
        {
            reactor.AutoTemp = false;
            reactor.TargetTurbineOutput = PowerPlan.Turbine(demand, fuel);
            reactor.TargetFissionRate = PowerPlan.Fission(reactor.TargetTurbineOutput, fuel);
        }

        steady = reactor.PowerOn && PowerPlan.Settled(reactor.Temperature, Output(reactor), demand, fuel) ? steady + deltaTime : 0f;
        return StateStatus.Running;
    }
}
