using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;

namespace FlyBrainTrauma;

internal static class CrewSenses
{
    public static void Observe(AICharacter bot, FlyCrewController controller, List<CrewGoal> goals)
    {
        var scene = controller.Scene;
        float danger = Danger(bot, controller);
        if (CrewAction.LowOxygenGear(bot, carriedOnly: !controller.OnBoard && danger > 0f) is { } gear)
        {
            goals.Add(new(CrewTask.Oxygen, gear, 1f));
        }

        if (danger > 0f)
        {
            goals.Add(new(controller.OnBoard ? CrewTask.DivingGear : CrewTask.Safety, bot, danger));
        }

        foreach (Order order in scene.Orders)
        {
            if (OrderedGoal(bot, order) is { } goal && StillNeeded(bot, controller, goal))
            {
                goals.Add(goal);
            }
        }

        if (bot.Submarine is null || controller.Regional && bot.Submarine != NpcIdentity.Home(bot))
        {
            return;
        }

        foreach (Hull hull in controller.Scene.Rooms)
        {
            float severity = VisibleFire(bot, hull);
            if (severity > 0f && AIObjectiveExtinguishFires.IsValidTarget(hull, bot))
            {
                Sense(CrewTask.Fire, hull, 0.75f + 0.2f * severity);
            }
        }

        foreach (Gap gap in scene.Gaps)
        {
            if (!gap.Removed && gap.ConnectedWall != null && gap.Open > 0 && AIObjectiveFixLeaks.IsValidTarget(gap, bot))
            {
                float severity = AIObjectiveFixLeaks.GetLeakSeverity(gap) / 100f;
                Sense(CrewTask.Leak, gap, bot.IsMechanic ? 0.65f + 0.3f * severity : 0.26f + 0.09f * severity,
                    bot.IsMechanic ? null : "mechanical");
            }
        }

        if (!controller.Regional && bot.IsEngineer)
        {
            foreach (var reactor in scene.Reactors)
            {
                if (NeedsOperator(bot, controller, reactor.Item))
                {
                    Sense(CrewTask.Operate, reactor.Item, reactor.PowerOn ? 0.91f : 0.98f);
                }
            }
        }

        foreach (Item item in scene.Items)
        {
            if (item.Removed || item.ParentInventory != null || !CrewScene.Visible(bot, item))
            {
                continue;
            }

            if (item.Submarine != bot.Submarine)
            {
                continue;
            }

            if (!controller.Regional && item.GetComponent<Reactor>() is { } reactor)
            {
                if (Overheating(bot, item, reactor))
                {
                    Sense(CrewTask.Shutdown, item, bot.IsEngineer ? 0.99f : 0.34f, bot.IsEngineer ? null : "electrical");
                    continue;
                }

                if (!bot.IsEngineer && NeedsOperator(bot, controller, item))
                {
                    Sense(CrewTask.Operate, item, 0.26f, "electrical");
                }
            }

            if (RepairableBy(bot, controller, item))
            {
                bool minor = AIObjectiveRepairItems.NearlyFullCondition(item);
                bool followUp = scene.RepairSearch.HasValue && !scene.Repaired.Contains(item);
                if (minor && !followUp && !scene.Orders.Exists(order => Applies(order, CrewTask.Repair, item) &&
                    (order.TargetEntity == item || !scene.Repaired.Contains(item))))
                {
                    continue;
                }

                float severity = AIObjectiveRepairItems.GetTargetPriority(item, bot) / 100f;
                bool electrical = Requires(item, "electrical");
                bool mechanical = Requires(item, "mechanical");
                bool qualified = bot.IsEngineer && electrical || bot.IsMechanic && mechanical || !electrical && !mechanical;
                bool urgent = controller.OnBoard || bot.IsMechanic && electrical || bot.IsEngineer && mechanical || item.ConditionPercentage < 35f ||
                    item.GetComponent<Reactor>() != null && item.ConditionPercentage < 50f;
                float strength = qualified ? (minor ? 0.45f : 0.61f + 0.28f * severity) : urgent ? 0.25f + 0.09f * severity : 0f;
                Sense(CrewTask.Repair, item, strength, qualified ? null : electrical ? "electrical" : "mechanical");
            }
        }

        if (Patient(bot, controller, bot))
        {
            Sense(CrewTask.Rescue, bot, 0.4f + 0.55f * (1f - AIObjectiveRescueAll.GetVitalityFactor(bot) / 100f));
        }

        foreach (Character other in scene.People)
        {
            if (!CrewScene.Visible(bot, other))
            {
                continue;
            }

            if (Intruder(bot, other))
            {
                Sense(CrewTask.Combat, other, bot.IsSecurity ? 0.9f : 0.65f);
            }
            else if (Patient(bot, controller, other))
            {
                float injury = other.IsUnconscious ? 1f : 1f - AIObjectiveRescueAll.GetVitalityFactor(other) / 100f;
                Sense(CrewTask.Rescue, other, bot.IsMedic ? 0.6f + 0.35f * injury : 0.26f + 0.09f * injury,
                    bot.IsMedic ? null : "medical");
            }
        }

        void Sense(CrewTask task, ISpatialEntity target, float strength, string? backup = null)
        {
            Order? request = null;
            foreach (Order order in scene.Orders)
            {
                if (Applies(order, task, target) && (request == null || order.ManualPriority > request.ManualPriority))
                {
                    request = order;
                }
            }

            if (request != null)
            {
                strength = task == CrewTask.Repair && request.TargetEntity == target
                    ? 1f : Math.Max(strength, OrderStrength(request));
            }
            else if (strength <= 0f || backup != null && !(controller.OnBoard && task is CrewTask.Leak or CrewTask.Repair) &&
                scene.SpecialistNear(target, backup))
            {
                return;
            }

            goals.Add(new(task, target, strength, request));
        }
    }

    public static void InspectRooms(AICharacter bot, FlyCrewController controller, List<CrewGoal> goals, ulong update, ulong? since)
    {
        if (bot.Submarine is null || bot.CurrentHull is null)
        {
            return;
        }

        var scene = controller.Scene;
        Order? repairOrder = scene.Orders.Find(IsRepairOrder);
        foreach (var (room, visited) in scene.LastVisit)
        {
            if (visited >= since || room == bot.CurrentHull || !CanInspect(bot, controller, room) ||
                controller.Regional && room.Submarine != NpcIdentity.Home(bot))
            {
                continue;
            }

            float interest = visited is { } last ? Math.Min(0.8f, 0.3f + (update - last) / 3600f) : 1f;
            if (room.IsWetRoom)
            {
                interest *= 0.7f;
            }

            goals.Add(new(CrewTask.Inspect, room, interest, repairOrder));
        }
    }

    public static void ObserveIdle(AICharacter bot, FlyCrewController controller, List<CrewGoal> goals, ulong update)
    {
        if (bot.Submarine is null || bot.CurrentHull is null)
        {
            return;
        }

        InspectRooms(bot, controller, goals, update, null);
        var scene = controller.Scene;
        Order? repairOrder = scene.Orders.Find(IsRepairOrder);

        foreach (Item item in scene.Items)
        {
            if (CanCheck(bot, item) && CrewScene.Visible(bot, item))
            {
                goals.Add(new(CrewTask.Check, item, repairOrder == null ? 0.52f : 0.22f));
            }
        }

        foreach (Character other in scene.People)
        {
            if (CrewScene.Visible(bot, other) && CanVisit(bot, controller, other))
            {
                goals.Add(new(CrewTask.Socialize, other, repairOrder == null ? 0.5f : 0.2f));
            }
        }
    }

    private static bool CanCheck(AICharacter bot, Item item) =>
        !item.Removed && item.ParentInventory == null && item.Submarine == bot.Submarine &&
        item.CurrentHull == bot.CurrentHull && item.IsInteractable(bot) && !item.IgnoreByAI(bot) &&
        (bot.IsMechanic && Requires(item, "mechanical") || bot.IsEngineer && Requires(item, "electrical") ||
         bot.IsCaptain && item.GetComponent<Steering>() != null || bot.IsSecurity && item.GetComponent<Turret>() != null ||
         bot.IsAssistant && item.Repairables.Count > 0);

    private static bool CanInspect(AICharacter bot, FlyCrewController controller, Hull hull) =>
        !hull.Removed && hull.Submarine != null && hull.Submarine == bot.Submarine && hull.RectWidth >= 200 &&
        hull.CeilingHeight >= 170f && !controller.UnreachableHulls.Contains(hull) &&
        (hull != bot.CurrentHull || hull.WaterPercentage < 20f && hull.OxygenPercentage >= 50f &&
            hull.LethalPressure <= 0f && VisibleFire(bot, hull) == 0f);

    private static bool CanVisit(AICharacter bot, FlyCrewController controller, Character other) =>
        other != bot && other.TeamID == bot.TeamID && !other.Removed && other.Enabled && other.IsHuman &&
        !other.IsDead && !other.IsUnconscious && !other.IsIncapacitated && !other.IsClimbing &&
        other.CurrentHull is { } room && CanInspect(bot, controller, room) &&
        other.SelectedItem == null && other.SelectedCharacter == null && !other.IsKeyDown(InputType.Aim) &&
        Microsoft.Xna.Framework.Vector2.DistanceSquared(bot.WorldPosition, other.WorldPosition) <= 800f * 800f;

    public static float VisibleFire(AICharacter bot, Hull room)
    {
        float size = 0;
        foreach (var fire in room.FireSources)
        {
            if (CrewScene.Visible(bot, fire))
            {
                size += fire.Size.X;
            }
        }
        return Math.Clamp(size / 500f, 0f, 1f);
    }

    public static bool Perceived(AICharacter bot, CrewGoal goal) => goal.Task switch
    {
        CrewTask.Inspect => true,
        CrewTask.Wait when goal.Target is OrderTarget => true,
        CrewTask.Fire => VisibleFire(bot, (Hull)goal.Target) > 0,
        CrewTask.Operate when goal.Target is Item { Removed: false } item && item.GetComponent<Reactor>() is { } reactor &&
            bot.AIController is FlyCrewController controller => goal.Order?.TargetItemComponent == reactor || controller.ServicedReactor == item ||
                bot.IsEngineer && !controller.Regional && item.Submarine == bot.Submarine || CrewScene.Visible(bot, item),
        _ => CrewScene.Visible(bot, goal.Target)
    };

    public static bool StillNeeded(AICharacter bot, FlyCrewController controller, CrewGoal goal)
    {
        if (controller.OnBoard && !controller.Aboard(goal.Target) || !Perceived(bot, goal) ||
            goal.Order != null && !controller.Scene.Orders.Contains(goal.Order))
        {
            return false;
        }

        return goal.Task switch
        {
            CrewTask.Safety => !controller.OnBoard && Danger(bot, controller) > 0f,
            CrewTask.DivingGear => controller.OnBoard && Danger(bot, controller) > 0f,
            CrewTask.Oxygen => CrewAction.LowOxygenGear(bot, carriedOnly: !controller.OnBoard && Danger(bot, controller) > 0f) == goal.Target,
            CrewTask.Fire => AIObjectiveExtinguishFires.IsValidTarget((Hull)goal.Target, bot),
            CrewTask.Leak => AIObjectiveFixLeaks.IsValidTarget((Gap)goal.Target, bot),
            CrewTask.Repair => RepairableBy(bot, controller, (Item)goal.Target),
            CrewTask.Rescue => Patient(bot, controller, (Character)goal.Target),
            CrewTask.Combat => Intruder(bot, (Character)goal.Target),
            CrewTask.Follow => goal.Target is Character { IsDead: false, Enabled: true } && goal.Target != bot,
            CrewTask.Wait => goal.Target is not OrderTarget { Hull.Removed: true },
            CrewTask.Fetch => goal.Target is Item item && item.GetRootInventoryOwner() is not Character && item.IsInteractable(bot),
            CrewTask.Operate when goal.Order != null => CanOperate(bot, goal.Order, (Item)goal.Target),
            CrewTask.Operate => NeedsOperator(bot, controller, (Item)goal.Target),
            CrewTask.Shutdown => goal.Target is Item machine && machine.GetComponent<Reactor>() is { } reactor &&
                Overheating(bot, machine, reactor),
            CrewTask.Check => CanCheck(bot, (Item)goal.Target),
            CrewTask.Inspect => CanInspect(bot, controller, (Hull)goal.Target),
            CrewTask.Socialize => CanVisit(bot, controller, (Character)goal.Target),
            _ => false
        };
    }

    private static float Danger(AICharacter bot, FlyCrewController controller)
    {
        if (controller.OnBoard)
        {
            bool gear = controller.NeedsDivingGear(bot.CurrentHull, out bool suit, controller.ObjectiveManager);
            if (suit && !bot.IsProtectedFromPressure)
            {
                return 1f;
            }

            return (gear || bot.InWater || bot.IsLowInOxygen) && bot.NeedsAir &&
                !HumanAIController.HasDivingGear(bot, 0.01f) ? 1f : 0f;
        }

        if (bot.CurrentHull is not { } hull || bot.IsLowInOxygen || hull.LethalPressure > 0f && !bot.IsProtectedFromPressure)
        {
            return 1f;
        }

        if ((bot.InWater || hull.OxygenPercentage < 30f) && bot.NeedsAir &&
            !HumanAIController.HasDivingGear(bot, 0.01f))
        {
            return 1f;
        }

        if (hull.FireSources.Exists(f => f.DamagesCharacters && f.IsInDamageRange(bot, f.DamageRange)))
        {
            return 1f;
        }

        foreach (var other in controller.Scene.People)
        {
            if (CanThreaten(bot, other) && CrewScene.Visible(bot, other) && other.CurrentHull == hull && Intruder(bot, other))
            {
                return 0.8f;
            }
        }
        return 0f;
    }

    public static bool CanThreaten(AICharacter bot, Character other) =>
        other.TeamID != bot.TeamID && !other.Removed && !other.IsDead && other.Enabled && !other.IsEscorted;

    private static bool Intruder(AICharacter bot, Character other) =>
        CanThreaten(bot, other) && AIObjectiveFightIntruders.IsValidTarget(other, bot, targetCharactersInOtherSubs: false);

    private static bool Patient(AICharacter bot, FlyCrewController controller, Character other)
    {
        if (!other.Enabled || other.CurrentHull == null || other.IsDead || other.IsPet || other.IsInstigator ||
            !HumanAIController.IsFriendly(bot, other, onlySameTeam: true, ignorePacifiedCreatures: true))
        {
            return false;
        }

        if (bot != other && !bot.IsMedic && !other.IsUnconscious && other.Bleeding < 5f && other.Oxygen >= 0f &&
            !controller.Scene.Orders.Exists(order => Applies(order, CrewTask.Rescue, other)))
        {
            return false;
        }

        return AIObjectiveRescueAll.GetVitalityFactor(other) < AIObjectiveRescueAll.GetVitalityThreshold(controller.ObjectiveManager, bot, other) &&
            (bot != other && other.Oxygen < 0f || AIObjectiveRescueAll.GetTreatableAfflictions(other, ignoreTreatmentThreshold: false).Any());
    }

    private static bool RepairableBy(AICharacter bot, FlyCrewController controller, Item item) =>
        AIObjectiveRepairItems.IsValidTarget(item, bot) &&
        (item.CurrentHull is not { } room || VisibleFire(bot, room) == 0);

    public static bool Requires(Item item, string skill) =>
        item.Repairables.Exists(r => r.RequiredSkills.Exists(s => s.Identifier == skill));

    private static bool Overheating(AICharacter bot, Item item, Reactor reactor) =>
        reactor is { PowerOn: true, TemperatureCritical: true, CurrentlyControlledBySignals: false, LastUserWasPlayer: false } &&
        item.Submarine == bot.Submarine && item.Submarine?.TeamID == bot.TeamID &&
        item.Condition > 0f && item.IsInteractable(bot) && !item.IgnoreByAI(bot);

    private static bool NeedsOperator(AICharacter bot, FlyCrewController controller, Item item)
    {
        if (item.Removed || item.Submarine != bot.Submarine || item.Submarine?.TeamID != bot.TeamID ||
            item.GetComponent<Reactor>() is not { TemperatureCritical: false, CurrentlyControlledBySignals: false } reactor ||
            reactor.LastUserWasPlayer && (!reactor.PowerOn || !reactor.AutoTemp || reactor.LastUser?.SelectedItem == item) ||
            controller.Scene.ShutdownOrders.Contains(reactor) || reactor.DegreeOfSuccess(bot) <= 0.3f ||
            item.Condition <= 0f || item.CurrentHull is { FireSources.Count: > 0 } || !item.IsInteractable(bot) || item.IgnoreByAI(bot))
        {
            return false;
        }

        if (!reactor.PowerOn)
        {
            return bot.IsEngineer;
        }

        return controller.ServicedReactor == item || !reactor.AutoTemp && reactor.LastAIUser == bot ||
            (bot.IsEngineer || reactor.AutoTemp || reactor.LastAIUser == bot) && CrewAction.NeedsFuel(item);
    }

    private static float OrderStrength(Order order) =>
        0.75f + 0.2f * Math.Clamp((float)order.ManualPriority / CharacterInfo.HighestManualOrderPriority, 0f, 1f);

    private static bool IsRepairOrder(Order order) =>
        order.Identifier == "repairsystems" || order.Identifier == "repairmechanical" || order.Identifier == "repairelectrical";

    private static bool Applies(Order order, CrewTask task, ISpatialEntity target)
    {
        if (order.TargetEntity != null && order.TargetEntity != target && (target as Gap)?.FlowTargetHull != order.TargetEntity)
        {
            return false;
        }

        return task switch
        {
            CrewTask.Repair => IsRepairOrder(order) && (order.AppropriateSkill.IsEmpty || Requires((Item)target, order.AppropriateSkill.Value)),
            CrewTask.Fire => order.Identifier == "extinguishfires",
            CrewTask.Leak => order.Identifier == "fixleaks",
            CrewTask.Rescue => order.Identifier == "rescue",
            CrewTask.Combat => order.Identifier == "fightintruders",
            _ => false
        };
    }

    private static CrewGoal? OrderedGoal(AICharacter bot, Order order)
    {
        float strength = OrderStrength(order);
        return order.Identifier.Value.ToLowerInvariant() switch
        {
            "follow" when order.OrderGiver != null => new(CrewTask.Follow, order.OrderGiver, strength, order),
            "wait" => new(CrewTask.Wait, order.TargetSpatialEntity ?? bot, strength, order),
            "getitem" when (order.TargetEntity as Item ?? order.TargetItemComponent?.Item) is { } item => new(CrewTask.Fetch, item, strength, order),
            "operateweapons" when order.TargetItemComponent is Turret && order.ConnectedController?.Item is { } station =>
                new(CrewTask.Operate, station, strength, order),
            "operatereactor" or "steer" or "pumpwater" or "setchargepct" when order.TargetItemComponent?.Item is { } device =>
                new(CrewTask.Operate, device, strength, order),
            _ => null
        };
    }

    private static bool CanOperate(AICharacter bot, Order order, Item station)
    {
        var device = order.TargetItemComponent;
        if (device.Item.Removed || !station.IsInteractable(bot) || device is not (Turret or Reactor) && !CrewScene.Visible(bot, device.Item))
        {
            return false;
        }

        return device switch
        {
            ReactorBase reactor => order.Option == "powerup" && reactor is not Reactor { TemperatureCritical: true } ||
                order.Option == "shutdown" && reactor.PowerOn,
            Pump pump when order.Option == "pumpout" => !pump.IsOn || pump.FlowPercentage > -99.9f,
            Pump pump when order.Option == "pumpin" => !pump.IsOn || pump.FlowPercentage < 99.9f,
            Pump pump => order.Option == "stoppumping" && pump.IsOn,
            PowerContainer battery => float.TryParse(order.Option.Value, out float ratio) && Math.Abs(battery.RechargeRatio - Math.Clamp(ratio, 0f, 1f)) >= 0.05f,
            Steering or Turret => true,
            _ => false
        };
    }
}
