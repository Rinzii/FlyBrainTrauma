using System;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace FlyBrainTrauma;

internal static class CrewAction
{
    private const float LowFuelPercent = 10f;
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

    public static bool InReach(Character bot, CrewGoal goal)
    {
        if (goal.Target == bot || goal.Task == CrewTask.Oxygen)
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
            if (goal.Task == CrewTask.Inspect)
            {
                return hull == bot.CurrentHull && (MathF.Abs(bot.WorldPosition.X - hull.WorldPosition.X) <= 125f ||
                    bot.AIController is FlyCrewController { PathSteering.CurrentPath.Finished: true });
            }

            return hull == bot.CurrentHull || goal.Task == CrewTask.Fire && bot.CanSeeTarget(hull);
        }

        float reach = goal.Task switch
        {
            CrewTask.Combat => 700f,
            CrewTask.Leak => 200f,
            CrewTask.Follow => 150f,
            CrewTask.Socialize => 180f,
            CrewTask.Wait => 80f,
            _ => 100f
        };

        return Vector2.DistanceSquared(bot.WorldPosition, goal.Target.WorldPosition) <= reach * reach &&
               (goal.Target is Gap gap ? gap.linkedTo.Contains(bot.CurrentHull) : bot.CanSeeTarget(goal.Target));
    }

    public static AIObjectiveGoTo Navigate(Character bot, AIObjectiveManager manager, CrewGoal goal)
    {
        return new AIObjectiveGoTo(Destination(goal), bot, manager, getDivingGearIfNeeded: !goal.Idle)
        {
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
            (CrewTask.Fire, Hull hull) => new AIObjectiveExtinguishFire(bot, hull, manager),
            (CrewTask.Leak, Gap gap) => new AIObjectiveFixLeak(gap, bot, manager),
            (CrewTask.Repair, Item item) => new AIObjectiveRepairItem(bot, item, manager),
            (CrewTask.Rescue, Character patient) => new Treatment(bot, manager).For(patient),
            (CrewTask.Combat, Character enemy) => new AIObjectiveCombat(bot, enemy, AIObjectiveCombat.CombatMode.Offensive, manager),
            (CrewTask.Operate, Item item) => Operate(bot, manager, item, goal.Order),
            (CrewTask.Shutdown, Item item) when item.GetComponent<Reactor>() is { } reactor =>
                new AIObjectiveOperateItem(reactor, bot, manager, "shutdown".ToIdentifier(), requireEquip: false) { Override = false },
            (CrewTask.Fetch, Item item) => new AIObjectiveGetItem(bot, item, manager, equip: false) { MustBeSpecificItem = true },
            _ => null
        };
    }

    private static AIObjective DivingGear(Character bot, AIObjectiveManager manager, FlyCrewController crew)
    {
        crew.NeedsDivingGear(bot.CurrentHull, out bool needsSuit, manager);
        return new AIObjectiveFindDivingGear(bot, needsSuit, manager);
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

    public static bool NeedsFuel(Item station) => NeedsFuel(station, out _);

    private static bool NeedsFuel(Item station, out Item? remaining)
    {
        remaining = null;
        foreach (Item rod in station.ContainedItems)
        {
            if (!rod.HasTag(Tags.ReactorFuel) || rod.Condition <= 0f)
            {
                continue;
            }

            if (rod.ConditionPercentage >= LowFuelPercent)
            {
                return false;
            }

            if (remaining == null || rod.ConditionPercentage < remaining.ConditionPercentage)
            {
                remaining = rod;
            }
        }

        return true;
    }

    public static void Refuel(Character bot, AIObjectiveManager manager, AIObjectiveOperateItem operation)
    {
        if (operation.Option != "powerup" || operation.CurrentSubObjective != null ||
            operation.Component is not Reactor { PowerOn: true, TemperatureCritical: false } reactor ||
            !bot.CanInteractWith(reactor.Item, out _, checkLinked: false) || !NeedsFuel(reactor.Item, out var remaining) ||
            reactor.Item.GetComponent<ItemContainer>() is not { } container)
        {
            return;
        }

        float minimum = remaining == null ? 1f : LowFuelPercent;
        operation.AddSubObjective(new AIObjectiveContainItem(bot, Tags.ReactorFuel, container, manager)
        {
            checkInventory = false,
            Equip = true,
            ConditionLevel = minimum,
            TargetSlot = remaining == null ? null : container.Inventory.FindIndex(remaining),
            GetItemFetchPriority = rod => rod.Container?.GetComponent<ReactorBase>() == null &&
                rod.ConditionPercentage >= minimum ? rod.ConditionPercentage / 100f : 0f,
            RemoveExisting = remaining != null,
            RemoveExistingPredicate = rod => rod == remaining,
            RemoveMax = 1,
            StoreRemovedItems = true
        });
    }

    private static AIObjective? Operate(Character bot, AIObjectiveManager manager, Item item, Order? order)
    {
        if (order is null)
        {
            return item.GetComponent<Reactor>() is { } reactor
                ? new AIObjectiveOperateItem(reactor, bot, manager, "powerup".ToIdentifier(), requireEquip: false) { Override = false }
                : null;
        }

        if (order.TargetItemComponent is Steering steering)
        {
            steering.PosToMaintain = steering.Item.Submarine?.WorldPosition;
        }

        return new AIObjectiveOperateItem(order.TargetItemComponent, bot, manager, order.Option, requireEquip: false,
            useController: order.UseController, controller: order.ConnectedController)
        {
            Repeat = order.Identifier != "setchargepct",
            Override = order.OrderGiver is { IsCommanding: true }
        };
    }
}
