using System;
using System.Globalization;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace FlyBrainTrauma;

internal static class CrewAction
{
    public const float FreshAmmo = 25f;
    private const float LowOxygenPercent = 10f;

    private sealed class ReplaceTank(Character bot, ItemContainer gear, AIObjectiveManager manager)
        : AIObjectiveContainItem(bot, Tags.OxygenSource, gear, manager)
    {
        protected override bool AllowOutsideSubmarine => true;
        protected override bool AllowInAnySub => true;
    }

    private sealed class Treatment(Character bot, AIObjectiveManager manager) : AIObjectiveRescueAll(bot, manager)
    {
        public AIObjective For(Character patient) => ObjectiveConstructor(patient);
    }

    private static ISpatialEntity Destination(CrewGoal goal) =>
        goal is { Task: CrewTask.Fetch, Target: Item target } && target.GetRootInventoryOwner() is Item container
            ? container : goal.Target;

    public static bool CanDismount(Character bot)
    {
        var body = bot.AnimController;
        if (body.InWater)
        {
            return true;
        }

        if (bot.CurrentHull is not { } room || body.GetHeightFromFloor() is < -0.1f or > 0.1f)
        {
            return false;
        }

        float deck = ConvertUnits.ToSimUnits(room.Rect.Y - room.Rect.Height);
        return body.GetColliderBottom().Y >= deck - 0.1f;
    }

    public static bool CanDouse(Character bot) => bot.Inventory?.FindItemByTag(Tags.FireExtinguisher) is { Condition: > 0f };

    public static bool InReach(Character bot, CrewGoal goal)
    {
        if (goal.Target == bot || goal.Task is CrewTask.Oxygen or CrewTask.Undress or CrewTask.Fire or CrewTask.Prune)
        {
            return true;
        }

        var destination = Destination(goal);
        if (bot.IsClimbing && (!CanDismount(bot) ||
            AIObjectiveGoTo.GetTargetHull(destination) is { } room && room != bot.CurrentHull))
        {
            return false;
        }

        if (destination is Item item)
        {
            return bot.CanInteractWith(item, out _, checkLinked: false);
        }

        if (goal is { Task: CrewTask.Rescue, Target: Character patient })
        {
            return bot.CanInteractWith(patient);
        }

        if (goal.Target is Hull hull)
        {
            if (goal.Visit)
            {
                return hull == bot.CurrentHull && (MathF.Abs(bot.WorldPosition.X - hull.WorldPosition.X) <= 125f ||
                    bot.AIController is FlyCrewController { PathSteering.CurrentPath.Finished: true });
            }

            return hull == bot.CurrentHull;
        }

        float reach = goal.Task switch
        {
            CrewTask.Combat => 700f,
            CrewTask.Leak => 200f,
            CrewTask.Follow => 150f,
            CrewTask.Socialize => 180f,
            CrewTask.Pastime => 120f,
            CrewTask.Wait => 80f,
            _ => 100f
        };

        return Vector2.DistanceSquared(bot.WorldPosition, goal.Target.WorldPosition) <= reach * reach &&
               (goal.Target is Gap gap ? CrewScene.Borders(bot.CurrentHull, gap) : bot.CanSeeTarget(goal.Target));
    }

    public static AIObjectiveGoTo Navigate(Character bot, AIObjectiveManager manager, CrewGoal goal)
    {
        bool dressed = (!goal.Idle || goal.Target is Hull { IsWetRoom: true }) && goal.Task != CrewTask.Retreat;
        bool supplied = bot.AIController is not FlyCrewController { Crew: true, OnBoard: true } crew || CrewSenses.SuitLeft(bot, crew);
        return new AIObjectiveGoTo(Destination(goal), bot, manager, getDivingGearIfNeeded: dressed && supplied)
        {
            IsFindDivingGearSubObjective = !dressed,
            AllowGoingOutside = bot.CurrentHull == null && bot.AIController is FlyCrewController { Regional: false },
            IsFollowOrder = goal.Task == CrewTask.Follow,
            IsWaitOrder = goal.Task == CrewTask.Wait,
            SpeakIfFails = false,
            requiredCondition = () => InReach(bot, goal)
        };
    }

    public static AIObjective? Start(Character bot, AIObjectiveManager manager, CrewGoal goal)
    {
        return (goal.Task, goal.Target) switch
        {
            (CrewTask.Safety, _) => new AIObjectiveFindSafety(bot, manager),
            (CrewTask.DivingGear, _) when bot.AIController is FlyCrewController { OnBoard: true } crew =>
                DivingGear(bot, manager, crew),
            (CrewTask.Oxygen, Item gear) => OxygenSwap(bot, manager, gear),
            (CrewTask.Fire, Hull hull) => new Douse(bot, hull, manager),
            (CrewTask.Prune, Hull hull) => new Prune(bot, hull, manager),
            (CrewTask.Leak, Gap gap) => new AIObjectiveFixLeak(gap, bot, manager),
            (CrewTask.Repair, Item item) => new AIObjectiveRepairItem(bot, item, manager),
            (CrewTask.Rescue, Character patient) => new Treatment(bot, manager).For(patient),
            (CrewTask.Combat, Character enemy) => new AIObjectiveCombat(bot, enemy, AIObjectiveCombat.CombatMode.Offensive, manager),
            (CrewTask.Operate, Item item) when item.GetComponent<Reactor>() is { } reactor && goal.Order?.Option != "shutdown" =>
                new Tend(bot, reactor, manager, goal.Order, goal.Watching),
            (CrewTask.Operate, Item item) when item.GetComponent<Steering>() is { } helm && goal.Order?.Option != "navigatetactical" &&
                bot.AIController is FlyCrewController crew => new Helm(bot, helm, manager, goal.Order, crew.Scene),
            (CrewTask.Operate, Item) when goal.Order is { } order => Operate(bot, manager, order),
            (CrewTask.Operate, Item item) when item.GetComponent<PowerContainer>() is { } battery && bot.AIController is FlyCrewController crew =>
                Recharge(bot, manager, crew, battery),
            (CrewTask.Shutdown, Item item) when item.GetComponent<Reactor>() is { } reactor =>
                new AIObjectiveOperateItem(reactor, bot, manager, "shutdown".ToIdentifier(), requireEquip: false) { Override = false },
            (CrewTask.Fetch, Item item) => new AIObjectiveGetItem(bot, item, manager, equip: goal.Order == null) { MustBeSpecificItem = true },
            (CrewTask.Undress, Item suit) => new Stow(bot, suit, manager),
            (CrewTask.Tidy, Item item) when bot.AIController is FlyCrewController crew && Merge.Partner(bot, crew, item) != null => new Merge(bot, item, manager),
            (CrewTask.Tidy, Item item) when item.ParentInventory == bot.Inventory => new Stow(bot, item, manager),
            (CrewTask.Tidy, Item item) => new AIObjectiveCleanupItem(item, bot, manager),
            (CrewTask.Defend, Item station) => Defend(bot, manager, station),
            (CrewTask.Drain, Item item) when item.GetComponent<Pump>() is { } pump =>
                new AIObjectiveOperateItem(pump, bot, manager, "pumpout".ToIdentifier(), requireEquip: false) { Override = false },
            (CrewTask.Reload, Item item) when item.GetComponent<ItemContainer>() is { } loader => Reload(bot, manager, loader),
            (CrewTask.Pastime, _) when bot.AIController is FlyCrewController crew => Pastimes.Start(bot, manager, crew, goal),
            (CrewTask.Errand, _) when goal.Order is { } order && bot.AIController is FlyCrewController crew => crew.Issued(order),
            _ => null
        };
    }

    private static AIObjective? Defend(Character bot, AIObjectiveManager manager, Item station)
    {
        if (bot.AIController is not FlyCrewController crew || station.GetComponent<Controller>() is not { } controls)
        {
            return null;
        }

        Turret? gun = null;
        foreach (var post in crew.Scene.Guns)
        {
            if (post.Station == station && (gun == null || crew.Scene.Besieged(post.Gun)))
            {
                gun = post.Gun;
            }
        }

        return gun == null ? null : new AIObjectiveOperateItem(gun, bot, manager, Identifier.Empty, requireEquip: false,
            useController: true, controller: controls)
        {
            Repeat = true,
            Override = false
        };
    }

    private static AIObjective Reload(Character bot, AIObjectiveManager manager, ItemContainer loader) =>
        new AIObjectiveContainItem(bot, loader.ContainableItemIdentifiers, loader, manager)
        {
            Equip = true,
            AllowToFindDivingGear = false,
            ConditionLevel = FreshAmmo,
            ItemCount = loader.Inventory.AllItems.Count(static shell => shell.ConditionPercentage >= FreshAmmo) + 1,
            RemoveExistingWhenNecessary = true,
            StoreRemovedItems = true,
            GetItemFetchPriority = shell => shell.Container?.HasTag(Tags.TurretAmmoSource) == true ? 0f : 1f
        };

    private static AIObjective DivingGear(Character bot, AIObjectiveManager manager, FlyCrewController crew)
    {
        crew.NeedsDivingGear(bot.CurrentHull, out bool needsSuit, manager);
        return new AIObjectiveFindDivingGear(bot, needsSuit || crew.Scene.Threatened, manager);
    }

    public static Item? LowOxygenGear(AICharacter bot, bool carriedOnly)
    {
        if (!bot.NeedsAir || bot.Inventory == null)
        {
            return null;
        }

        var suit = bot.GetEquippedItem(Tags.HeavyDivingGear, InvSlotType.InnerClothes | InvSlotType.OuterClothes);
        var gear = NeedsTank(suit) ? suit : bot.GetEquippedItem(Tags.LightDivingGear, InvSlotType.Head);
        if (gear == null || gear != suit && !NeedsTank(gear))
        {
            return null;
        }

        if (carriedOnly && bot.Inventory.FindItem(tank => tank.HasTag(Tags.OxygenSource) &&
            TankPriority(tank) > 0f, recursive: true) == null)
        {
            return null;
        }

        return gear;
    }

    private static bool NeedsTank(Item? gear)
    {
        if (gear == null || !gear.HasTag(Tags.DivingGear) || gear.GetComponent<ItemContainer>() is not { } container ||
            container.FindSuitableSubContainerIndex(Tags.OxygenSource) is not { } slot)
        {
            return false;
        }

        var tank = container.Inventory.GetItemAt(slot);
        return tank == null || !tank.HasTag(Tags.OxygenSource) || tank.ConditionPercentage < LowOxygenPercent;
    }

    private static float TankPriority(Item tank) => tank.ConditionPercentage >= LowOxygenPercent &&
        tank.Container?.HasTag(Tags.DivingGear) != true ? tank.ConditionPercentage / 100f : 0f;

    private static AIObjective OxygenSwap(Character bot, AIObjectiveManager manager, Item gear)
    {
        var container = gear.GetComponent<ItemContainer>();
        var swap = new ReplaceTank(bot, container, manager)
        {
            checkInventory = false,
            TargetSlot = container.FindSuitableSubContainerIndex(Tags.OxygenSource),
            AllowToFindDivingGear = false,
            IsFindDivingGearSubObjective = true,
            AllowDangerousPressure = bot.IsProtectedFromPressure,
            ConditionLevel = LowOxygenPercent,
            GetItemFetchPriority = TankPriority,
            RemoveExisting = true,
            RemoveMax = 1,
            StoreRemovedItems = true
        };

        swap.RemoveExistingPredicate = swap.IsInTargetSlot;
        return swap;
    }

    private static AIObjective? Recharge(Character bot, AIObjectiveManager manager, FlyCrewController crew, PowerContainer battery)
    {
        if (CrewSenses.ChargeRate((AICharacter)bot, crew, battery.Item) is not { } rate)
        {
            return null;
        }

        crew.Scene.ChargeRates[battery] = rate;
        return new AIObjectiveOperateItem(battery, bot, manager, rate.ToString(CultureInfo.InvariantCulture).ToIdentifier(), requireEquip: false);
    }

    private static AIObjective Operate(Character bot, AIObjectiveManager manager, Order order) =>
        new AIObjectiveOperateItem(order.TargetItemComponent, bot, manager, order.Option, requireEquip: false,
            useController: order.UseController, controller: order.ConnectedController)
        {
            Repeat = order.Identifier != "setchargepct",
            Override = order.OrderGiver is { IsCommanding: true }
        };
}
