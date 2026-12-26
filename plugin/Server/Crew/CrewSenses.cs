using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.MapCreatures.Behavior;

namespace FlyBrainTrauma;

internal static class CrewSenses
{
    private const float FloodedPercent = 15f;
    private const float LowAmmo = 20f;
    private const float ScanSeconds = 0.25f;
    private const float HeatMargin = 150f;
    private const float HeatDetour = 10000f;
    private static readonly Identifier Supercapacitor = "supercapacitor".ToIdentifier();

    public static Post Station(Character bot) => bot.IsSecurity ? Post.Security : bot.IsMedic ? Post.Medic : bot.IsCaptain ? Post.Captain :
        bot.IsEngineer ? Post.Engineer : bot.IsMechanic ? Post.Mechanic : Post.Hand;

    public static bool Welder(Character bot) => bot.IsMechanic || bot.IsEngineer;

    private static bool KeepsReactor(AICharacter bot, FlyCrewController controller) =>
        bot.IsEngineer || controller.Crew && !controller.Scene.OnCall(Post.Engineer);

    public static void Observe(AICharacter bot, FlyCrewController controller, List<CrewGoal> goals)
    {
        var scene = controller.Scene;
        float danger = Danger(bot, controller);
        if (CrewAction.LowOxygenGear(bot, carriedOnly: !controller.OnBoard && danger > 0f) is { } gear)
        {
            goals.Add(new(CrewTask.Oxygen, gear, 1f));
        }

        if (danger > 0f && !controller.OnBoard)
        {
            goals.Add(new(CrewTask.Safety, bot, danger));
        }
        else if (danger > 0f && SuitForMe(bot, controller, desperate: true))
        {
            goals.Add(new(CrewTask.DivingGear, bot, danger));
        }
        else if (Prudent(bot, controller))
        {
            goals.Add(new(CrewTask.DivingGear, bot, 0.8f));
        }

        if (controller.Crew && Peril(bot, controller, danger) is > 0f and var peril && Refuge(bot, controller) is { } refuge)
        {
            goals.Add(new(CrewTask.Retreat, refuge, peril));
        }

        foreach (Order order in scene.Orders)
        {
            if (OrderedGoal(bot, order) is not { } goal)
            {
                continue;
            }

            if (goal.Task == CrewTask.Errand)
            {
                Reassess(controller, order);
            }

            if (StillNeeded(bot, controller, goal))
            {
                goals.Add(goal);
            }
        }

        if (bot.Submarine is null || controller.Regional && bot.Submarine != NpcIdentity.Home(bot))
        {
            return;
        }

        foreach (Hull hull in scene.Burning)
        {
            if (AIObjectiveExtinguishFires.IsValidTarget(hull, bot))
            {
                Sense(CrewTask.Fire, hull, (0.75f + 0.2f * VisibleFire(bot, hull)) * (Frail(bot) ? 0.7f : 1f));
            }
        }

        if (controller.Crew)
        {
            foreach (Hull room in scene.Overgrown)
            {
                bool handy = bot.IsMechanic || bot.IsEngineer;
                Sense(CrewTask.Prune, room, handy ? 0.75f : 0.45f, handy ? null : "mechanical");
            }

            ObserveCalls(bot, scene, goals);
            ObserveGuns(bot, scene, goals);
            if (LooseSuit(bot, controller) is { } spare)
            {
                goals.Add(new(CrewTask.Undress, spare, 0.7f));
            }

            foreach (Item loader in scene.Loaders)
            {
                if (NeedsAmmo(bot, loader) && CrewScene.Aware(bot))
                {
                    goals.Add(new(CrewTask.Reload, loader, bot.IsSecurity ? 0.8f : 0.55f));
                }
            }
        }

        foreach (Gap gap in scene.Gaps)
        {
            if (!gap.Removed && gap.ConnectedWall != null && gap.Open > 0 && AIObjectiveFixLeaks.IsValidTarget(gap, bot))
            {
                float severity = AIObjectiveFixLeaks.GetLeakSeverity(gap) / 100f;
                Sense(CrewTask.Leak, gap, bot.IsMechanic ? 0.65f + 0.3f * severity : bot.IsEngineer || bot.IsAssistant ? 0.45f + 0.2f * severity : 0.26f + 0.09f * severity,
                    bot.IsMechanic ? null : "mechanical");
            }
        }

        bool keeper = KeepsReactor(bot, controller);
        if (!controller.Regional && keeper)
        {
            foreach (var reactor in scene.Reactors)
            {
                if (NeedsOperator(bot, controller, reactor.Item))
                {
                    Sense(CrewTask.Operate, reactor.Item, !bot.IsEngineer ? 0.6f : reactor.PowerOn && !reactor.TemperatureCritical ? 0.91f : 0.98f);
                }
            }
        }

        if (controller.Crew && bot.IsCaptain)
        {
            foreach (var helm in scene.Helms)
            {
                if (Sails(bot, controller, helm.Item))
                {
                    Sense(CrewTask.Operate, helm.Item, 0.85f);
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
                if (Overheating(bot, controller, item, reactor))
                {
                    Sense(CrewTask.Shutdown, item, bot.IsEngineer ? 0.99f : 0.34f, bot.IsEngineer ? null : "electrical");
                    continue;
                }

                if (!keeper && NeedsOperator(bot, controller, item))
                {
                    Sense(CrewTask.Operate, item, 0.26f, "electrical");
                }
            }

            if (ChargeRate(bot, controller, item) != null)
            {
                Sense(CrewTask.Operate, item, 0.6f);
            }

            if (controller.Crew && Flooding(bot, item))
            {
                Sense(CrewTask.Drain, item, bot.IsMechanic || bot.IsAssistant ? 0.7f : 0.3f, bot.IsMechanic ? null : "mechanical");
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
                float strength = qualified ? (minor ? 0.45f : 0.55f + 0.24f * severity + 0.02f * Importance(item)) : urgent ? 0.25f + 0.09f * severity : 0f;
                Sense(CrewTask.Repair, item, strength, qualified ? null : electrical ? "electrical" : "mechanical");
            }
        }

        if (Patient(bot, controller, bot))
        {
            Sense(CrewTask.Rescue, bot, 0.4f + 0.55f * (1f - AIObjectiveRescueAll.GetVitalityFactor(bot) / 100f));
        }

        foreach (Character other in scene.People)
        {
            if (CrewScene.Visible(bot, other) && Patient(bot, controller, other))
            {
                float injury = other.IsUnconscious ? 1f : 1f - AIObjectiveRescueAll.GetVitalityFactor(other) / 100f;
                Sense(CrewTask.Rescue, other, bot.IsMedic ? 0.6f + 0.35f * injury : other.IsUnconscious ? 0.5f : 0.26f + 0.09f * injury,
                    bot.IsMedic ? null : "medical");
            }
        }

        var intruders = scene.People.FindAll(other => CrewScene.Visible(bot, other) && Intruder(bot, other));
        if (controller.Attacker is { } attacker && Intruder(bot, attacker) && !intruders.Contains(attacker))
        {
            intruders.Add(attacker);
        }

        float resolve = bot.IsSecurity ? 0.9f : 0.65f;
        if (controller.Crew)
        {
            resolve = Odds.Resolve(Muster.Chances(bot, scene, intruders), Arms.Ready(bot), bot.IsSecurity);
            scene.Muster.Observe(bot, controller, intruders);
            scene.Menaced = !controller.Ashore && (intruders.Count > 0 || scene.Intrusions.Count > 0 || scene.Muster.Stirred(bot, scene));
            Arms.Offer(bot, controller, goals);
            scene.Muster.Offer(bot, controller, intruders, goals);
        }

        foreach (Character intruder in intruders)
        {
            Sense(CrewTask.Combat, intruder, controller.Crew ? resolve + scene.Muster.Focus(intruder, bot, controller) : resolve);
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
        Order? repairOrder = scene.Orders.Find(order => IsSearchOrder(order) && !(controller.Ashore && IsShipOrder(order)));
        foreach (var (room, visited) in scene.LastVisit)
        {
            if (visited >= since || since == null && (scene.Avoids(room) || Heated(scene, room)) || room == bot.CurrentHull || !CanInspect(bot, controller, room) ||
                room.IsWetRoom && !PumpRounds(bot, controller, room) && !HumanAIController.HasDivingGear(bot, 0.01f) || controller.Regional && room.Submarine != NpcIdentity.Home(bot))
            {
                continue;
            }

            float interest = (since, visited) switch
            {
                (null, { } last) => Math.Min(0.6f, 0.1f + (update - last) / 28800f),
                (null, null) => 0.7f,
                (_, { } last) => Math.Min(0.8f, 0.3f + (update - last) / 3600f),
                _ => 1f
            };

            if (room.IsWetRoom)
            {
                interest *= PumpRounds(bot, controller, room) ? 1.2f : 0.7f;
            }

            if (room.Submarine == controller.Scene.Port)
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
        Shore.Offer(bot, controller, goals, update);
        Order? repairOrder = scene.Orders.Find(IsSearchOrder);
        if (controller.Crew)
        {
            goals.Add(CrewGoal.Pastime(Deed.Laze, bot));
            if (scene.Leisure)
            {
                Pastimes.Offer(bot, controller, goals);
            }

            ObserveChores(bot, controller, goals);
            foreach (var (station, gun) in scene.Guns)
            {
                if (CanGuard(bot, scene, station, gun) && !goals.Exists(goal => goal.Task == CrewTask.Defend && goal.Target == station))
                {
                    goals.Add(new(CrewTask.Defend, station, 0.9f, null, Deed.Watch));
                }
            }

            foreach (var reactor in scene.Reactors)
            {
                if (CanWatch(bot, controller, reactor.Item))
                {
                    goals.Add(new(CrewTask.Operate, reactor.Item, 0.49f));
                }
            }
        }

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

    private static void ObserveCalls(AICharacter bot, CrewScene scene, List<CrewGoal> goals)
    {
        foreach (Hull room in scene.Flooded)
        {
            if ((bot.IsMechanic || bot.IsAssistant) && room != bot.CurrentHull && !room.Removed && room.Submarine == bot.Submarine)
            {
                goals.Add(new(CrewTask.Respond, room, bot.IsMechanic ? 0.75f : 0.55f));
            }
        }

        foreach (Hull room in scene.Struck.Keys)
        {
            if (room != bot.CurrentHull && !room.Removed && !goals.Exists(goal => goal.Task == CrewTask.Respond && goal.Target == room))
            {
                goals.Add(new(CrewTask.Respond, room, bot.IsMechanic ? 0.8f : bot.IsAssistant || bot.IsEngineer ? 0.55f : 0.35f));
            }
        }

        scene.Casualties.Clear();
        scene.Intrusions.Clear();
        if (GameMain.GameSession?.CrewManager is not { } crew)
        {
            return;
        }

        foreach (var call in crew.ActiveOrders)
        {
            if (call.Order is not { IsReport: true, TargetEntity: Hull room, OrderGiver: { } caller } report || room == bot.CurrentHull ||
                room.Submarine != bot.Submarine || !scene.Hears(caller))
            {
                continue;
            }

            if (report.Identifier == "requestfirstaid")
            {
                scene.Casualties.Add(room);
            }
            else if (scene.Burning.Contains(room) || scene.Overgrown.Contains(room))
            {
                continue;
            }
            else if (!scene.Rooms.Contains(room) && report.Identifier != "reportballastflora")
            {
                scene.Warn(room);
            }

            if (report.Identifier == "reportintruders")
            {
                scene.Intrusions.Add(room);
            }

            if (!goals.Exists(goal => goal.Task == CrewTask.Respond && goal.Target == room))
            {
                bool equipped = report.Identifier == "reportfire" && CrewAction.CanDouse(bot) && !Frail(bot);
                bool suited = report.Identifier == "reportballastflora" ? bot.IsMechanic || bot.IsEngineer : report.HasAppropriateJob(bot);
                Post? expert = report.Identifier.Value switch
                {
                    "requestfirstaid" => Post.Medic,
                    "reportbreach" => Post.Mechanic,
                    "reportintruders" => Post.Security,
                    _ => null
                };

                bool armed = report.Identifier == "reportintruders" && Arms.Ready(bot);
                goals.Add(new(CrewTask.Respond, room, equipped || suited ? 0.8f : armed ? 0.7f : expert is { } post && !scene.OnCall(post) ? 0.6f : 0.35f));
            }
        }
    }

    private static void ObserveGuns(AICharacter bot, CrewScene scene, List<CrewGoal> goals)
    {
        if (!bot.IsSecurity && scene.Heard.Exists(peer => FreeGunner(peer, bot, scene)))
        {
            return;
        }

        foreach (var (station, gun) in scene.Guns)
        {
            if (CanDefend(bot, scene, station, gun) && !goals.Exists(goal => goal.Task == CrewTask.Defend && goal.Target == station))
            {
                goals.Add(new(CrewTask.Defend, station, bot.IsSecurity || CrewScene.Visible(bot, station) ? 0.9f : 0.75f));
            }
        }
    }

    private static bool FreeGunner(Character peer, AICharacter bot, CrewScene scene) => peer.IsSecurity && !Muster.Hurt(peer) &&
        !scene.Muster.Breached(peer.CurrentHull, bot, scene) && peer.AIController is not FlyCrewController { Embattled: true } &&
        !scene.Guns.Any(post => post.Station == peer.SelectedItem && scene.Besieged(post.Gun)) &&
        (!peer.IsPlayer || scene.Guns.Any(post => post.Station.CurrentHull == peer.CurrentHull));

    private static void ObserveChores(AICharacter bot, FlyCrewController controller, List<CrewGoal> goals)
    {
        const int strays = 4;
        foreach (Item item in controller.Scene.Leftovers)
        {
            if (Misplaced(bot, controller, item))
            {
                goals.Add(new(CrewTask.Tidy, item, 0.8f));
            }
        }

        foreach (Item load in controller.Scene.Adrift)
        {
            if (Stray(bot, load) && (load.CurrentHull == bot.CurrentHull || controller.Scene.Routes.ContainsKey(load.CurrentHull)))
            {
                goals.Add(new(CrewTask.Tidy, load, bot.IsAssistant ? 0.7f : 0.6f));
            }
        }

        Merge.Offer(bot, controller, goals);
        int found = 0;
        foreach (Item item in Item.CleanableItems)
        {
            if (item.CurrentHull == bot.CurrentHull && Stray(bot, item) && CrewScene.Visible(bot, item) && !controller.Scene.Leftovers.Contains(item))
            {
                goals.Add(new(CrewTask.Tidy, item, bot.IsAssistant ? 0.6f : 0.5f));
                if (++found == strays)
                {
                    break;
                }
            }
        }
    }

    private static bool Stray(AICharacter bot, Item item) => item.ParentInventory == null &&
        AIObjectiveCleanupItems.IsValidTarget(item, bot, checkInventory: true, allowUnloading: false);

    private static bool Misplaced(AICharacter bot, FlyCrewController controller, Item item) =>
        Stray(bot, item) || !item.Removed && item.ParentInventory == bot.Inventory && controller.Scene.Leftovers.Contains(item);

    private static bool NeedsAmmo(AICharacter bot, Item loader) => loader.Submarine == bot.Submarine &&
        loader.GetComponent<ItemContainer>() is { } magazine && magazine.Inventory.AllItems.Sum(static shell => shell.ConditionPercentage) < LowAmmo * magazine.Capacity &&
        loader.IsInteractable(bot) && !loader.IgnoreByAI(bot) && AIObjectiveLoadItems.IsValidTarget(loader, bot) &&
        Item.ItemList.Any(shell => shell.Submarine == loader.Submarine && shell.ConditionPercentage >= CrewAction.FreshAmmo &&
            shell.HasIdentifierOrTags(magazine.ContainableItemIdentifiers) && shell.Container?.HasTag(Tags.TurretAmmoSource) != true &&
            (shell.GetRootInventoryOwner() is not Character bearer || bearer == bot) && shell.HasAccess(bot));

    private static Item? LooseSuit(AICharacter bot, FlyCrewController controller) =>
        !bot.InWater && !bot.IsClimbing && bot.CurrentHull is { IsWetRoom: false, OxygenPercentage: >= 40f, WaterPercentage: < 10f } room &&
        !controller.Scene.Threatened && !controller.NeedsDivingGear(room, out _, controller.ObjectiveManager) &&
        bot.GetEquippedItem(Tags.HeavyDivingGear, InvSlotType.OuterClothes | InvSlotType.InnerClothes) is { } suit &&
        !suit.HasTag(Tags.DivingGearWearableIndoors) ? suit : null;

    private static bool Flooding(AICharacter bot, Item item) =>
        item.GetComponent<Pump>() is { CanBeSelected: true, IsAutoControlled: false } pump && !item.HasTag(Tags.Ballast) &&
        item.ConditionPercentage > 0f && !item.IsClaimedByBallastFlora && item.Submarine == bot.Submarine && item.Submarine?.TeamID == bot.TeamID &&
        item.CurrentHull is { IsWetRoom: false, FireSources.Count: 0 } room && (item.InWater || room.WaterPercentage > 5f) &&
        (!pump.IsOn || pump.FlowPercentage > -99.9f) && item.IsInteractable(bot) && !item.IgnoreByAI(bot);

    private static bool CanMan(AICharacter bot, Item station, Turret gun) => !station.Removed && !gun.Item.Removed &&
        gun.Item.ConditionPercentage > 0f && station.Submarine == bot.Submarine && station.IsInteractable(bot) && !station.IgnoreByAI(bot);

    private static bool CanDefend(AICharacter bot, CrewScene scene, Item station, Turret gun) => CanMan(bot, station, gun) && scene.Besieged(gun);

    private static bool CanGuard(AICharacter bot, CrewScene scene, Item station, Turret gun) => bot.IsSecurity && scene.Port == null &&
        scene.Struck.Count == 0 && CanMan(bot, station, gun);

    public static bool Flooded(Hull room) => !room.IsWetRoom && room.WaterPercentage > FloodedPercent;

    private static bool Explosive(Hull room) => Item.DangerousItems.Any(item => item.CurrentHull == room && item.Prefab.Identifier != "ballastfloratoxins");

    public static bool Attached(BallastFloraBranch branch) =>
        !branch.Removed && branch.Health > 0f && !branch.DisconnectedFromRoot && !branch.IsRootGrowth;

    public static bool Overgrown(Character bot, Hull room)
    {
        const int edges = 2;
        foreach (var flora in BallastFloraBehavior.EntityList)
        {
            if (!flora.HasBrokenThrough || flora.Parent?.Submarine != bot.Submarine)
            {
                continue;
            }

            int seen = 0;
            foreach (var branch in flora.Branches)
            {
                if (branch.CurrentHull == room && Attached(branch) && (branch.IsRoot || ++seen > edges))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static Hull? VineSource(Character bot, Hull room)
    {
        foreach (var flora in BallastFloraBehavior.EntityList)
        {
            if (!flora.HasBrokenThrough || flora.Parent?.Submarine != bot.Submarine)
            {
                continue;
            }

            foreach (var branch in flora.Branches)
            {
                if (branch.CurrentHull == room && Attached(branch) && branch.ParentBranch?.CurrentHull is { } source && source != room)
                {
                    return source;
                }
            }
        }

        return null;
    }

    public static bool Exposed(AICharacter bot, FlyCrewController controller) =>
        bot.CurrentHull is { } room && (Explosive(room) || Danger(bot, controller) > 0f ||
            Scorching(bot) != null && !controller.Dousing);

    public static Hull? Scorching(Character bot) => bot.CurrentHull is { } here
        ? Hull.HullList.Find(room => room.Submarine == here.Submarine && Burns(room, bot.WorldPosition, here))
        : null;

    private static bool Burns(Hull source, Microsoft.Xna.Framework.Vector2 position, Hull here) =>
        source.FireSources.Exists(fire => fire.DamagesCharacters && fire.IsInDamageRange(position, fire.DamageRange) &&
            (source == here || source.GetApproximateDistance(fire.WorldPosition, position, here, 10000f, 0f, 0.75f) <=
                fire.Size.X + fire.DamageRange + fire.FlameHeight));

    private static bool Heated(CrewScene scene, Hull room) => scene.Burning.Any(source =>
        source.FireSources.Exists(fire => fire.IsInDamageRange(room.WorldPosition, fire.DamageRange + HeatMargin)));

    private static bool Breathable(Hull room) => room.LethalPressure <= 0f && room.WaterPercentage < 20f && room.OxygenPercentage >= 40f;

    public static bool Dry(AICharacter bot) => bot.CurrentHull is { } room && Breathable(room);

    public static bool Habitable(AICharacter bot, CrewScene scene, Hull room) =>
        (Breathable(room) || room.IsWetRoom && room.LethalPressure <= 0f) && VisibleFire(bot, room) == 0f && !Explosive(room) &&
        !scene.People.Exists(other => other.CurrentHull == room && Intruder(bot, other));

    private static float Peril(AICharacter bot, FlyCrewController controller, float danger)
    {
        if (bot.CurrentHull is not { } room)
        {
            return 0f;
        }

        if (Explosive(room))
        {
            return 1f;
        }

        bool drowning = danger > 0f && (!Breathable(room) || !Habitable(bot, controller.Scene, room)) && (room.LethalPressure > 0f || !SuitAtHand(bot, controller));
        float peril = drowning ? 0.75f : 0f;
        float injury = 1f - Math.Clamp(bot.Vitality / bot.MaxVitality, 0f, 1f);
        if (Scorching(bot) != null)
        {
            peril = MathF.Max(peril, controller.Dousing && !Frail(bot) ? 0.3f + 0.6f * injury : 0.7f + 0.3f * injury);
        }

        var intruders = controller.Scene.People.FindAll(other => CrewScene.Visible(bot, other) && Intruder(bot, other));
        return intruders.Exists(other => other.CurrentHull == room)
            ? MathF.Max(peril, Drives.Dread(1f - injury, bot.IsSecurity, Muster.Chances(bot, controller.Scene, intruders))) : peril;
    }

    public static bool Frail(AICharacter bot) => bot.Vitality < bot.MaxVitality * 0.5f;

    private static Hull? Refuge(AICharacter bot, FlyCrewController controller)
    {
        if (controller.Refuge is { } chosen && chosen != bot.CurrentHull && Sheltered(bot, controller, chosen))
        {
            return chosen;
        }

        if (controller.Scene.Muster.Leader(bot, controller.Scene) is { CurrentHull: { } haven } && haven != bot.CurrentHull && Sheltered(bot, controller, haven))
        {
            return haven;
        }

        Hull? nearest = null;
        float shortest = float.MaxValue;
        foreach (var (room, length) in controller.Scene.Routes)
        {
            float distance = length + (Heated(controller.Scene, room) ? HeatDetour : 0f);
            if (distance < shortest && room != bot.CurrentHull && Sheltered(bot, controller, room))
            {
                nearest = room;
                shortest = distance;
            }
        }

        return nearest;
    }

    private static bool Sheltered(AICharacter bot, FlyCrewController controller, Hull room) => !room.Removed && !room.IsWetRoom &&
        room.Submarine == bot.Submarine && controller.Scene.Routes.ContainsKey(room) && !controller.Scene.Avoids(room) &&
        !controller.UnreachableHulls.Contains(room) && !controller.Scene.Muster.Contested(room, bot, controller.Scene) &&
        !controller.Scene.Burning.Any(source => Burns(source, room.WorldPosition, room));

    private static bool Free(Item suit) => !suit.Removed && suit.CurrentHull != null && suit.GetRootInventoryOwner() is not Character;

    private static bool HasSuit(Character bot, FlyCrewController controller) =>
        controller.Scene.Suits.Any(suit => !suit.Removed && suit.GetRootInventoryOwner() == bot);

    public static bool SuitLeft(Character bot, FlyCrewController controller) => HasSuit(bot, controller) || controller.Scene.Suits.Any(Free);

    private static bool SuitAtHand(AICharacter bot, FlyCrewController controller) => HasSuit(bot, controller) ||
        controller.Scene.Suits.Any(suit => Free(suit) && controller.Scene.Routes.ContainsKey(suit.CurrentHull));

    private static bool Prudent(AICharacter bot, FlyCrewController controller) => controller.Crew && controller.Scene.Threatened &&
        !bot.IsProtectedFromPressure && !HumanAIController.HasDivingSuit(bot) && SuitAtHand(bot, controller) &&
        SuitForMe(bot, controller, desperate: false);

    public static bool SuitForMe(AICharacter bot, FlyCrewController controller, bool desperate)
    {
        if (HasSuit(bot, controller))
        {
            return true;
        }

        int left = controller.Scene.Suits.Count(Free);
        int wanted = controller.Crew && !Welder(bot) ? controller.Scene.UnsuitedWelders : 0;
        return left > wanted || left > 0 && desperate && Refuge(bot, controller) == null;
    }

    public static bool Skilled(AICharacter bot, CrewGoal goal) => goal.Task switch
    {
        CrewTask.Repair when goal.Target is Item item => bot.IsEngineer && Requires(item, "electrical") || bot.IsMechanic && Requires(item, "mechanical"),
        CrewTask.Leak or CrewTask.Drain => bot.IsMechanic,
        CrewTask.Prune => bot.IsMechanic || bot.IsEngineer,
        CrewTask.Rescue => bot.IsMedic,
        CrewTask.Combat or CrewTask.Defend or CrewTask.Reload => bot.IsSecurity,
        CrewTask.Operate or CrewTask.Shutdown => !goal.ReactorWork || bot.IsEngineer,
        _ => true
    };

    private static void Reassess(FlyCrewController controller, Order order)
    {
        if (controller.Issued(order) is not { } duty)
        {
            return;
        }

        if (!controller.Carrying(duty))
        {
            duty.Update(ScanSeconds);
        }

        duty.CalculatePriority();
    }

    private static bool Outstanding(FlyCrewController controller, Order? order) =>
        order != null && controller.Issued(order) is { IsAllowed: true, IsCompleted: false, Priority: > 0f };

    private static bool CanCheck(AICharacter bot, Item item) =>
        !item.Removed && item.ParentInventory == null && item.Submarine == bot.Submarine && item.GetComponent<Door>() == null &&
        item.CurrentHull == bot.CurrentHull && item.IsInteractable(bot) && !item.IgnoreByAI(bot) &&
        (bot.IsMechanic && Requires(item, "mechanical") || bot.IsEngineer && Requires(item, "electrical") ||
         bot.IsCaptain && item.GetComponent<Steering>() != null || bot.IsSecurity && item.GetComponent<Turret>() != null ||
         bot.IsAssistant && item.Repairables.Count > 0);

    private static bool CanInspect(AICharacter bot, FlyCrewController controller, Hull hull)
    {
        bool rounds = PumpRounds(bot, controller, hull);
        return !hull.Removed && hull.Submarine != null && controller.Reaches(hull.Submarine) && !controller.UnreachableHulls.Contains(hull) &&
            (rounds || hull.RectWidth >= 200 && hull.CeilingHeight >= 170f) &&
            (hull != bot.CurrentHull || (rounds || hull.WaterPercentage < 20f && hull.OxygenPercentage >= 50f) &&
                hull.LethalPressure <= 0f && VisibleFire(bot, hull) == 0f);
    }

    private static bool PumpRounds(AICharacter bot, FlyCrewController controller, Hull room) =>
        bot.IsMechanic && controller.Crew && room.IsWetRoom && controller.Scene.PumpRooms.Contains(room);

    private static float Importance(Item item)
    {
        float most = -1f;
        foreach (Identifier tag in item.Prefab.Tags)
        {
            if (JobPrefab.ItemRepairPriorities.TryGetValue(tag, out float weight))
            {
                most = Math.Max(most, weight);
            }
        }

        return most < 0f ? 1f : most;
    }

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
        CrewTask.Inspect or CrewTask.Retreat or CrewTask.Undress or CrewTask.Tidy or CrewTask.Defend or CrewTask.Drain or CrewTask.Reload or
            CrewTask.Respond or CrewTask.Errand => CrewScene.Aware(bot),
        CrewTask.Wait or CrewTask.Follow or CrewTask.Fetch => CrewScene.Aware(bot),
        CrewTask.Operate when goal.Order != null => CrewScene.Aware(bot),
        CrewTask.Combat when bot.AIController is FlyCrewController { Attacker: { } attacker } && attacker == goal.Target => true,
        CrewTask.Fire => CrewScene.Aware(bot) && (VisibleFire(bot, (Hull)goal.Target) > 0f ||
            bot.AIController is FlyCrewController crew && crew.Scene.Burning.Contains((Hull)goal.Target)),
        CrewTask.Prune => CrewScene.Aware(bot),
        CrewTask.Leak => CrewScene.Notices(bot, (Gap)goal.Target),
        CrewTask.Operate when goal.Target is Item { Removed: false } item && item.GetComponent<Reactor>() is { } reactor &&
            bot.AIController is FlyCrewController controller => goal.Order?.TargetItemComponent == reactor || controller.ServicedReactor == item ||
                KeepsReactor(bot, controller) && !controller.Regional && item.Submarine == bot.Submarine || CrewScene.Visible(bot, item),
        CrewTask.Operate when goal.Sailing && bot.IsCaptain && bot.AIController is FlyCrewController { Crew: true } && goal.Target.Submarine == bot.Submarine =>
            CrewScene.Aware(bot),
        _ => CrewScene.Visible(bot, goal.Target)
    };

    public static bool StillNeeded(AICharacter bot, FlyCrewController controller, CrewGoal goal)
    {
        if (controller.OnBoard && !controller.Aboard(goal.Target) || !Perceived(bot, goal) ||
            goal.Order is { } order && !controller.Scene.Orders.Exists(request => CrewGoal.SameOrder(request, order)))
        {
            return false;
        }

        return goal.Task switch
        {
            CrewTask.Retreat => Sheltered(bot, controller, (Hull)goal.Target),
            CrewTask.Undress => LooseSuit(bot, controller) == goal.Target,
            CrewTask.Tidy => Misplaced(bot, controller, (Item)goal.Target) || Merge.Unfinished(bot, controller, (Item)goal.Target),
            CrewTask.Defend => controller.Scene.Guns.Any(post => post.Station == goal.Target && (CanDefend(bot, controller.Scene, post.Station, post.Gun) ||
                goal.GunWatch && CanGuard(bot, controller.Scene, post.Station, post.Gun))),
            CrewTask.Drain => Flooding(bot, (Item)goal.Target),
            CrewTask.Reload => NeedsAmmo(bot, (Item)goal.Target),
            CrewTask.Respond => goal.Target is Hull { Removed: false } room &&
                (!controller.Scene.Burning.Contains(room) && !controller.Scene.Overgrown.Contains(room) || controller.Scene.Casualties.Contains(room)),
            CrewTask.Prune => controller.Scene.Overgrown.Contains((Hull)goal.Target),
            CrewTask.Errand => Outstanding(controller, goal.Order),
            CrewTask.Safety => !controller.OnBoard && Danger(bot, controller) > 0f,
            CrewTask.DivingGear => controller.OnBoard && (Danger(bot, controller) > 0f && SuitForMe(bot, controller, desperate: true) || Prudent(bot, controller)),
            CrewTask.Oxygen => CrewAction.LowOxygenGear(bot, carriedOnly: !controller.OnBoard && Danger(bot, controller) > 0f) == goal.Target,
            CrewTask.Fire => AIObjectiveExtinguishFires.IsValidTarget((Hull)goal.Target, bot),
            CrewTask.Leak => AIObjectiveFixLeaks.IsValidTarget((Gap)goal.Target, bot),
            CrewTask.Repair => RepairableBy(bot, controller, (Item)goal.Target),
            CrewTask.Rescue => Patient(bot, controller, (Character)goal.Target),
            CrewTask.Combat => Intruder(bot, (Character)goal.Target),
            CrewTask.Follow when goal.Order == null => controller.Scene.Muster.Leader(bot, controller.Scene) == goal.Target,
            CrewTask.Wait when goal.Order == null => controller.Scene.Muster.Posted(bot, controller.Scene),
            CrewTask.Fetch when goal.Order == null => Arms.Wanted(bot, controller, (Item)goal.Target),
            CrewTask.Follow => goal.Target is Character { IsDead: false, Enabled: true } && goal.Target != bot,
            CrewTask.Wait => goal.Target is not OrderTarget { Hull.Removed: true },
            CrewTask.Fetch => goal.Target is Item item && item.GetRootInventoryOwner() is not Character && item.IsInteractable(bot),
            CrewTask.Operate when goal.Order != null => CanOperate(bot, goal.Order, (Item)goal.Target),
            CrewTask.Operate => NeedsOperator(bot, controller, (Item)goal.Target) || goal.Watching && CanWatch(bot, controller, (Item)goal.Target) ||
                ChargeRate(bot, controller, (Item)goal.Target) != null || Sails(bot, controller, (Item)goal.Target),
            CrewTask.Shutdown => goal.Target is Item machine && machine.GetComponent<Reactor>() is { } reactor &&
                Overheating(bot, controller, machine, reactor),
            CrewTask.Check => CanCheck(bot, (Item)goal.Target),
            CrewTask.Inspect => CanInspect(bot, controller, (Hull)goal.Target),
            CrewTask.Socialize => CanVisit(bot, controller, (Character)goal.Target),
            CrewTask.Pastime => (controller.Scene.Leisure || goal.Deed == Deed.Laze) && Pastimes.Possible(bot, controller, goal),
            _ => false
        };
    }

    public static bool Settled(AICharacter bot, FlyCrewController controller, CrewGoal goal) => (goal.Task, goal.Target) switch
    {
        (CrewTask.Leak, Gap gap) => gap.Removed || gap.Open <= 0f,
        (CrewTask.Fire, Hull room) => !room.Removed && room.FireSources.Count == 0,
        (CrewTask.Prune, Hull { Removed: false } room) => controller.Scene.Rooms.Contains(room) && !Overgrown(bot, room),
        (CrewTask.Rescue, Character { Removed: false, Enabled: true, IsDead: false, CurrentHull: not null } patient) => !Patient(bot, controller, patient),
        (CrewTask.Combat, Character { Removed: false } foe) => foe.IsDead || foe.IsUnconscious,
        (CrewTask.Drain, Item { Removed: false } item) => item.GetComponent<Pump>() is { IsOn: true, FlowPercentage: <= -99.9f },
        (CrewTask.Shutdown, Item { Removed: false } item) => item.GetComponent<Reactor>() is { PowerOn: false },
        (CrewTask.Defend, Item { Removed: false }) => !goal.GunWatch && controller.Scene.Guns.All(post => post.Station != goal.Target || !controller.Scene.Besieged(post.Gun)),
        _ => false
    };

    private static float Danger(AICharacter bot, FlyCrewController controller)
    {
        if (controller.OnBoard)
        {
            bool gear = controller.NeedsDivingGear(bot.CurrentHull, out bool suit, controller.ObjectiveManager);
            bool airless = bot.CurrentHull is not { } room || !Breathable(room);
            bool flooding = airless || controller.Scene.Breached || bot.CurrentHull is { WaterPercentage: > 5f };
            gear &= flooding;
            suit &= flooding;

            if (suit && !bot.IsProtectedFromPressure)
            {
                return 1f;
            }

            return (gear || bot.InWater || bot.IsLowInOxygen && airless) && bot.NeedsAir &&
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

    private static bool Overheating(AICharacter bot, FlyCrewController controller, Item item, Reactor reactor) =>
        reactor is { PowerOn: true, TemperatureCritical: true, CurrentlyControlledBySignals: false, LastUserWasPlayer: false } &&
        !Tend.Skilled(bot, reactor) && controller.Scene.Melting(reactor) &&
        item.Submarine == bot.Submarine && item.Submarine?.TeamID == bot.TeamID &&
        item.Condition > 0f && item.IsInteractable(bot) && !item.IgnoreByAI(bot);

    private static bool NeedsOperator(AICharacter bot, FlyCrewController controller, Item item)
    {
        if (item.Removed || item.Submarine != bot.Submarine || item.Submarine?.TeamID != bot.TeamID ||
            item.GetComponent<Reactor>() is not { CurrentlyControlledBySignals: false } reactor || reactor.TemperatureCritical && !Tend.Skilled(bot, reactor) ||
            reactor.LastUserWasPlayer && (!reactor.PowerOn || !reactor.AutoTemp || reactor.LastUser?.SelectedItem == item) ||
            controller.Scene.ShutdownOrders.Contains(reactor) || reactor.DegreeOfSuccess(bot) <= 0.3f ||
            item.Condition <= 0f || item.CurrentHull is { FireSources.Count: > 0 } || !item.IsInteractable(bot) || item.IgnoreByAI(bot))
        {
            return false;
        }

        bool rods = Timing.TotalTime >= controller.Scene.RodsGoneUntil;
        if (!reactor.PowerOn)
        {
            return KeepsReactor(bot, controller) && (rods || !Tend.Drained(item));
        }

        return controller.ServicedReactor == item || !reactor.AutoTemp && reactor.LastAIUser == bot ||
            bot.IsEngineer && reactor.Temperature > PowerPlan.Hot && !reactor.LastUserWasPlayer && Tend.Skilled(bot, reactor) ||
            (bot.IsEngineer || reactor.AutoTemp || reactor.LastAIUser == bot) && rods && Tend.Hungry(reactor);
    }

    private static bool Manned(Steering helm) => Helm.Hand(helm) is { IsPlayer: true } sailor && sailor.SelectedItem == helm.Item;

    private static bool Sails(AICharacter bot, FlyCrewController controller, Item item)
    {
        if (!bot.IsCaptain || !controller.Crew || item.Removed || item.Submarine != bot.Submarine || item.Condition <= 0f ||
            item.CurrentHull is not { FireSources.Count: 0 } || !item.IsInteractable(bot) || item.IgnoreByAI(bot) ||
            item.GetComponent<Steering>() is not { ControlledSub: { } ship } helm || Manned(helm) || Helm.Moored(helm))
        {
            return false;
        }

        bool underWay = controller.Scene.Voyages.TryGetValue(helm, out var voyage);
        if (underWay && voyage!.Captain != bot || !underWay && !(helm.AutoPilot && helm.HasPower))
        {
            return false;
        }

        var bearing = underWay ? voyage!.Bearing : Helm.Course(helm);
        return bearing != Bearing.Hold && !Helm.AtExit(ship, bearing) && !controller.Scene.Berthed(helm, bearing);
    }

    private static bool CanWatch(AICharacter bot, FlyCrewController controller, Item item) =>
        bot.IsEngineer && controller.Crew && !item.Removed && item.Submarine == bot.Submarine && item.Submarine.Velocity.LengthSquared() > 0.25f &&
        item.Condition > 0f && item.CurrentHull is { FireSources.Count: 0 } && item.IsInteractable(bot) && !item.IgnoreByAI(bot) &&
        item.GetComponent<Reactor>() is { PowerOn: true, CurrentlyControlledBySignals: false, LastUserWasPlayer: false } reactor && Tend.Skilled(bot, reactor);

    public static float? ChargeRate(AICharacter bot, FlyCrewController controller, Item item)
    {
        if (!bot.IsEngineer || !controller.Crew || item.Removed || item.Submarine != bot.Submarine || item.Condition <= 0f ||
            item.GetComponent<PowerContainer>() is not { CanBeSelected: true } battery || !item.IsInteractable(bot) || item.IgnoreByAI(bot) ||
            battery.HasBeenTuned && Math.Abs(controller.Scene.ChargeRates.GetValueOrDefault(battery, -1f) - battery.RechargeRatio) > 0.06f ||
            item.HasTag(Supercapacitor) && controller.Scene.Guns.Any(post => controller.Scene.Besieged(post.Gun)) ||
            controller.Scene.Reactors.FirstOrDefault(core => core.Item.Submarine == bot.Submarine) is not { PowerOn: true } reactor)
        {
            return null;
        }

        float demand = Tend.Demand(reactor);
        float added = Math.Max(0f, 0.5f - battery.RechargeRatio) * Tend.Share(reactor, battery.MaxRechargeSpeed);
        return PowerPlan.Charge(demand, Tend.Fuel(reactor), battery.ChargePercentage, added) is { } rate &&
            Math.Abs(rate - battery.RechargeRatio) >= 0.15f ? rate : null;
    }

    private static float OrderStrength(Order order) =>
        0.75f + 0.2f * Math.Clamp((float)order.ManualPriority / CharacterInfo.HighestManualOrderPriority, 0f, 1f);

    private static bool IsRepairOrder(Order order) =>
        order.Identifier == "repairsystems" || order.Identifier == "repairmechanical" || order.Identifier == "repairelectrical";

    public static bool IsShipOrder(Order order) =>
        IsRepairOrder(order) || order.Identifier == "fixleaks" || order.Identifier == "extinguishfires";

    private static bool IsSearchOrder(Order order) => IsShipOrder(order) || order.Identifier == "fightintruders" || order.Identifier == "rescue";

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
            "loaditems" or "refuelitems" or "chargebatteries" or "cleanupitems" or "deconstructitems" or "gardening" or "findweapon" or "pumpwater" =>
                new(CrewTask.Errand, bot, strength, order),
            _ => null
        };
    }

    private static bool CanOperate(AICharacter bot, Order order, Item station)
    {
        var device = order.TargetItemComponent;
        if (device.Item.Removed || !station.IsInteractable(bot))
        {
            return false;
        }

        return device switch
        {
            ReactorBase reactor => order.Option == "powerup" && (reactor is not Reactor { TemperatureCritical: true } hot || Tend.Skilled(bot, hot)) ||
                order.Option == "shutdown" && reactor.PowerOn,
            Pump pump when order.Option == "pumpout" => !pump.IsOn || pump.FlowPercentage > -99.9f,
            Pump pump when order.Option == "pumpin" => !pump.IsOn || pump.FlowPercentage < 99.9f,
            Pump pump => order.Option == "stoppumping" && pump.IsOn,
            PowerContainer battery => float.TryParse(order.Option.Value, out float ratio) && Math.Abs(battery.RechargeRatio - Math.Clamp(ratio, 0f, 1f)) >= 0.05f,
            Steering helm => !Manned(helm),
            Turret => true,
            _ => false
        };
    }
}
