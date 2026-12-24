using System;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace FlyBrainTrauma;

internal static class CrewAction
{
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
        if (goal.Target == bot)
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
