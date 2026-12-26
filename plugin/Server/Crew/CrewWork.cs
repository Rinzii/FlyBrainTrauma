using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace FlyBrainTrauma;

internal readonly record struct CrewGoal(CrewTask Task, ISpatialEntity Target, float Strength, Order? Order = null, Deed Deed = Deed.None, object? Thing = null)
{
    public const float Volunteer = 0.5f;
    private const float Leisure = 0.5f;

    public static CrewGoal Pastime(Deed deed, ISpatialEntity target, object? thing = null, float pull = 1f) =>
        new(CrewTask.Pastime, target, Leisure * pull, null, deed, thing);

    public bool Idle => Task is CrewTask.Inspect or CrewTask.Socialize or CrewTask.Check;
    public bool Spare => Idle || Task is CrewTask.Tidy or CrewTask.Undress or CrewTask.Reload or CrewTask.Pastime;
    public bool Visit => Idle || Task is CrewTask.Respond or CrewTask.Retreat;
    public bool Maintenance => Task is CrewTask.Repair or CrewTask.Leak;
    public bool HullBreach => Task == CrewTask.Leak && Target is Gap { IsRoomToRoom: false };
    public bool CanResume => Maintenance || Task == CrewTask.Rescue;
    public bool ReactorWork => Task == CrewTask.Operate && Target is Item item && item.GetComponent<Reactor>() != null;
    public bool Sailing => Task == CrewTask.Operate && Target is Item item && item.GetComponent<Steering>() != null;
    public bool GunWatch => Task == CrewTask.Defend && Deed == Deed.Watch;
    public bool Watching => GunWatch || ReactorWork && Order == null && Strength < Volunteer;
    public bool Meltdown => Task == CrewTask.Shutdown || ReactorWork && ((Item)Target).GetComponent<Reactor>().TemperatureCritical;
    public bool Stationed => Task is CrewTask.Follow or CrewTask.Wait;
    public bool Urgent => Task is CrewTask.Safety or CrewTask.Oxygen or CrewTask.DivingGear or CrewTask.Fire or CrewTask.Leak or CrewTask.Repair or CrewTask.Rescue or
        CrewTask.Shutdown or CrewTask.Operate or CrewTask.Retreat or CrewTask.Defend or CrewTask.Drain;
    public bool Exclusive => Task is CrewTask.Repair or CrewTask.Leak or CrewTask.Fetch or CrewTask.Operate or CrewTask.Shutdown or CrewTask.Rescue or
        CrewTask.Check or CrewTask.Tidy or CrewTask.Defend or CrewTask.Drain or CrewTask.Reload;

    public Motive Motive => Order != null ? Motive.Obey : Task switch
    {
        CrewTask.Combat or CrewTask.Defend => Motive.Fight,
        CrewTask.Safety or CrewTask.Retreat or CrewTask.Fetch => Motive.Flee,
        CrewTask.Rescue or CrewTask.Respond => Motive.Help,
        CrewTask.Tidy or CrewTask.Undress or CrewTask.Reload or CrewTask.Check => Motive.Chore,
        CrewTask.Inspect => Motive.Explore,
        CrewTask.Socialize or CrewTask.Follow => Motive.Company,
        CrewTask.Pastime => Deed is Deed.Rest or Deed.Laze ? Motive.Rest : Motive.Leisure,
        _ => Motive.Duty
    };

    public uint Cue => Task == CrewTask.Pastime ? Pastimes.Cue(this) : MemoryCue.Of(Task, Task == CrewTask.Errand ? Order?.Identifier.Value ?? "" : Target switch
    {
        Item item => item.Prefab.Identifier.Value,
        Character actor => actor.Info?.OriginalName ?? actor.SpeciesName.Value,
        Hull room => room.RoomName ?? room.DisplayName.Value,
        _ => ""
    });

    private bool Directed => Task is CrewTask.Operate or CrewTask.Errand;
    private uint TargetId => Target is Entity { IdFreed: false } entity ? entity.ID : unchecked((uint)System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Target)) & 0xffffffu;
    private uint ThingId => Thing switch
    {
        Item { IdFreed: false } item => item.ID,
        null => TargetId,
        _ => unchecked((uint)Thing.GetHashCode()) & 0xffffffu
    };

    public ulong Job => ((ulong)TargetId << 8) | (1u + (uint)Task);
    public ulong Key => Task == CrewTask.Pastime
        ? ((ulong)(((uint)Deed << 24) | ThingId) << 32) | (Deed == Deed.Give ? Job : 1u + (uint)Task)
        : Directed && Order is { } order
        ? ((ulong)unchecked((uint)HashCode.Combine(order.Identifier, order.Option, order.TargetEntity?.ID ?? 0, order.OrderGiver?.ID ?? 0)) << 32) | Job : Job;

    public bool Matches(CrewGoal? other) => other is { } goal && Task == goal.Task && (Task == CrewTask.Pastime ? Key == goal.Key : Target == goal.Target) && (!Directed || SameOrder(Order, goal.Order));

    public static bool SameOrder(Order? first, Order? second) => first == second || first != null && second != null && first.MatchesOrder(second) &&
        first.TargetSpatialEntity == second.TargetSpatialEntity && first.OrderGiver == second.OrderGiver;
}

internal sealed partial class CrewWork
{
    private const ulong ScanUpdates = 15;
    private const ulong RetryUpdates = 600;
    private const ulong LongRetryUpdates = 3600;
    private const ulong VisitUpdates = 900;
    private const ulong CrossingUpdates = 3600;
    private const ulong ShiftUpdates = 5400;
    private const ulong RememberUpdates = 1800;
    private const float Yield = 0.55f;
    private const float NoveltySeconds = 600f;
    private const float RoutineSeconds = 90f;
    private const float GlanceSeconds = 120f;
    private const float Glance = 0.05f;
    public const float EventSeconds = 10f;
    private const float EventRoutine = 0.35f;
    private const float StepSeconds = 1f / 60f;
    private const float FaintEase = 0.004f;
    private const float CriticalPercent = 35f;
    private readonly CrewIndex index;
    private readonly Deliberation mind = new();
    private readonly Foresight foresight;
    private readonly List<CrewGoal> goals = new();
    private readonly List<(CrewGoal Goal, float Appeal, float Distance)> field = new();
    private readonly List<Option> options = new();
    private readonly Dictionary<ulong, CrewGoal> offers = new();
    private readonly HashSet<ulong> yielded = new();
    private readonly Watch watch;
    private readonly Familiarity familiar = new(NoveltySeconds);
    private readonly Familiarity glances = new(GlanceSeconds);
    private bool easing;
    private float? mood;
    private float savored;
    private readonly Regard regard = new();
    private (CrewGoal Goal, float Before, float Seconds)? felt;
    private ulong stood;
    private ulong fought;
    private readonly List<(CrewGoal Goal, ulong Until)> cooldowns = new();
    private ulong nextScan;
    private ulong visitUntil;
    private ulong? contact;
    private ulong sustainUntil;
    private ulong lastSeen;
    private ulong clock;
    private ulong began;
    private string named = "";
    private readonly uint attention;
    private int phase;

    public CrewWork(CrewIndex index, ulong seed = 0, Post post = Post.Hand)
    {
        this.index = index;
        watch = new Watch(post);
        foresight = new Foresight(seed);
        attention = (uint)(seed ^ (seed >> 32));
        phase = (int)(attention % ScanUpdates);
    }

    public CrewGoal? Goal { get; private set; }
    public CrewGoal? Left => Offered(mind.Left);
    public CrewGoal? Right => Offered(mind.Right);
    public int Considering => mind.Field.Count;
    public string Outlook => index.Foresight ? $"foresight {foresight.Trust:0.00} after {foresight.Outcomes}" : "foresight off";

    private CrewGoal? Offered(ulong key) => key != 0 && offers.TryGetValue(key, out var goal) ? goal : null;

    public void Stop(FlyCrewController controller, string reason = "stopped")
    {
        if (Goal is { } ended)
        {
            Remember(reason);
            if (mood is { } before)
            {
                felt = (ended, before, savored);
            }
        }

        mood = null;
        savored = 0f;
        easing = false;
        controller.Drive(null, false);
        Goal = null;
        mind.Clear();
        offers.Clear();
        foresight.Abandon();
        contact = null;
        sustainUntil = 0;
        nextScan = 0;
        visitUntil = 0;
    }

    public void Rouse(FlyCrewController controller)
    {
        Stop(controller, "brain reset by command");
        cooldowns.Clear();
    }

    public CrewStimulus Sense(AICharacter bot, FlyCrewController controller, Drives drives, ulong update, bool learning)
    {
        clock = update;
        Relish(controller, drives, update);
        if (Goal is { } goal)
        {
            bool sated = mood.HasValue && !controller.Acting && !controller.Navigating;
            bool mended = goal is { Task: CrewTask.Repair, Target: Item { Removed: false, IsFullCondition: true } };
            bool expired = (goal.Idle || goal.GunWatch) && update >= visitUntil;
            if (controller.Failed || controller.Finished || expired || sated || !Pursue(bot, controller, goal, update))
            {
                bool lost = update - lastSeen > RememberUpdates;
                if (mended)
                {
                    controller.Scene.Repaired.Add((Item)goal.Target);
                }

                if (controller.Failed || expired && !goal.GunWatch || lost)
                {
                    foresight.Finish(false, update, learning);
                }
                else if (controller.Finished || mended && controller.Acting)
                {
                    foresight.Finish(true, update, learning);
                }

                if (controller.Finished && goal.Task == CrewTask.Inspect)
                {
                    drives.Discover(1f - familiar.Of(goal.Cue, update));
                    familiar.Expose(goal.Cue, 0.5f, update);
                }

                if (controller.Failed || sated || goal.Idle || goal.Task == CrewTask.Respond || lost)
                {
                    bool patient = goal.Task == CrewTask.Respond || (controller.Failed || expired) && goal.Spare;
                    cooldowns.Add((goal, update + (patient ? LongRetryUpdates : RetryUpdates)));
                }

                Stop(controller, controller.Failed ? $"failed {controller.Failure ?? controller.Setback}" : controller.Finished || mended ? "done" :
                    sated ? "had enough" : expired ? "moved on" : lost ? "lost sight of it" : "no longer needed");
            }
        }

        if (update >= nextScan)
        {
            Scan(bot, controller, drives, update);
            nextScan = update + ScanUpdates + (ulong)phase;
            phase = 0;
        }

        if (Goal is { } focused && controller.InReach(focused))
        {
            contact ??= update;
        }
        else
        {
            contact = null;
        }

        bool work = contact is { } start && Goal is { Stationed: false } job && CrewDrive.OfferContact(update - start, controller.Acting) &&
            (!controller.Acting || controller.Away(job) || (job.Task == CrewTask.Pastime ? easing : CrewSenses.Perceived(bot, job)));
        return contact.HasValue && mind is { Holding: true, Comparing: false }
            ? new CrewStimulus(0f, 0f, work, mind.Recall)
            : new CrewStimulus(mind.LeftStrength, mind.RightStrength, work, mind.Recall);
    }

    private void Relish(FlyCrewController controller, Drives drives, ulong update)
    {
        easing = false;
        if (Goal is not { Task: CrewTask.Pastime } goal || controller.Savor is not { } savor)
        {
            return;
        }

        float seconds = controller.Finished ? EventSeconds : StepSeconds;
        savor = savor with { Novelty = 1f - familiar.Of(goal.Cue, update) };
        mood = (mood ?? drives.Unease + savor.Relief * seconds) + drives.Staleness(savor, seconds);
        easing = drives.Enjoy(savor, seconds) > FaintEase * seconds;
        familiar.Expose(goal.Cue, controller.Finished ? EventRoutine : seconds / RoutineSeconds, update);
        savored += seconds;
        if (savored >= Regard.SliceSeconds && !controller.Finished)
        {
            felt = (goal, mood.Value, savored);
            mood = drives.Unease;
            savored = 0f;
        }
    }

    public (CrewGoal Goal, uint Reward, uint Punishment)? Reflect(Drives drives)
    {
        if (felt is not { } ended)
        {
            return null;
        }

        felt = null;
        var (reward, punishment) = regard.Weigh(ended.Goal.Key, ended.Before - drives.Unease, ended.Seconds);
        return (ended.Goal, reward, punishment);
    }

    private bool Pursue(AICharacter bot, FlyCrewController controller, CrewGoal goal, ulong update)
    {
        if (goal.Order is { } order && !controller.Scene.Orders.Exists(request => CrewGoal.SameOrder(request, order)) ||
            controller.OnBoard && !controller.Aboard(goal.Target))
        {
            return false;
        }

        if (goal.Task is CrewTask.DivingGear or CrewTask.Undress or CrewTask.Tidy or CrewTask.Reload && controller.Acting)
        {
            lastSeen = update;
            return controller.OnBoard && (goal.Task != CrewTask.DivingGear || CrewSenses.SuitForMe(bot, controller, desperate: true));
        }

        if ((goal.CanResume || controller.Away(goal)) && !CrewSenses.Perceived(bot, goal))
        {
            if (controller.RunningErrand)
            {
                lastSeen = update;
            }

            return goal.Target is not (Entity { Removed: true } or Character { IsDead: true } or Character { Enabled: false }) &&
                goal.Target.Submarine == bot.Submarine && update - lastSeen <= RememberUpdates;
        }

        lastSeen = update;
        return CrewSenses.StillNeeded(bot, controller, goal);
    }

    public void Apply(AICharacter bot, FlyCrewController controller, in Command command, ulong update)
    {
        clock = update;
        if (command.BrainId == 0 || !Walk.IsFresh(command, update) || command.Thrust > 0f ||
            Goal is { } active && controller.ClaimedByCrewmate(active))
        {
            Stop(controller, command.BrainId == 0 || !Walk.IsFresh(command, update) ? "brain went quiet" :
                command.Thrust > 0f ? "startled" : "crewmate took it");
            return;
        }

        if (Offered(mind.Observe(command, update)) is { } selected && !selected.Matches(Goal))
        {
            if (controller.ClaimedByCrewmate(selected) || !CrewSenses.StillNeeded(bot, controller, selected))
            {
                mind.Clear();
                nextScan = 0;
            }
            else
            {
                Stop(controller, "chose something else");
                Goal = selected;
                named = CrewBrain.Label(selected);
                began = update;
                lastSeen = update;
                Undertake(bot, controller, selected, update);
            }
        }

        bool act = contact is { } since && CrewDrive.Sustain(command, since, update, controller.Acting, ref sustainUntil);
        controller.Drive(Goal, act);
    }

    private void Undertake(AICharacter bot, FlyCrewController controller, CrewGoal goal, ulong update)
    {
        if (goal.Maintenance && controller.Scene.RepairSearch == null)
        {
            controller.Scene.RepairSearch = update;
            controller.Scene.Repaired.Clear();
        }

        if (goal.GunWatch)
        {
            visitUntil = update + ShiftUpdates;
        }
        else if (goal.Idle)
        {
            visitUntil = update + (goal.Target.Submarine == bot.Submarine ? VisitUpdates : CrossingUpdates);
        }

        if (!goal.Stationed && goal.Task != CrewTask.Pastime)
        {
            foresight.Begin(Imagine(bot, goal, goal.Strength, Distance(bot, goal)), update);
        }
    }

    private static float Distance(AICharacter bot, CrewGoal goal) =>
        ConvertUnits.ToSimUnits(Vector2.Distance(bot.WorldPosition, goal.Target.WorldPosition));

    private static Prospect Imagine(AICharacter bot, CrewGoal goal, float worth, float distance)
    {
        Vector2 position = ConvertUnits.ToSimUnits(goal.Target.WorldPosition);
        return new Prospect((int)goal.Task, (uint)goal.Job, worth, distance, position.X, position.Y, CrewSenses.Skilled(bot, goal), goal.Order != null);
    }

    private Duty Need(AICharacter bot, FlyCrewController controller, CrewGoal goal) => goal.Task == CrewTask.Inspect && watch.Sweeping ? Duty.Search :
        goal.Task == CrewTask.Undress || goal.Task == CrewTask.Reload && !yielded.Contains(goal.Key) ? Duty.Work : Optional(bot, goal) ? Duty.Spare : !controller.OnBoard ? Duty.Work : goal.Task switch
    {
        CrewTask.Oxygen => Duty.Air,
        CrewTask.DivingGear when CrewSenses.Scorching(bot) != null || CrewSenses.Dry(bot) => Duty.Hazard,
        CrewTask.DivingGear => Duty.Escape,
        _ when goal.Meltdown => Duty.Escape,
        CrewTask.Retreat => CrewSenses.Exposed(bot, controller) ? Duty.Escape : Duty.Shelter,
        CrewTask.Combat => Duty.Fight,
        CrewTask.Respond when controller.Scene.Muster.Breached(goal.Target as Hull, bot, controller.Scene) => Duty.Breach,
        CrewTask.Wait when goal.Order == null && controller.Scene.Muster.Breached(bot.CurrentHull, bot, controller.Scene) => Duty.Breach,
        CrewTask.Fetch or CrewTask.Follow or CrewTask.Wait when goal.Order == null => Duty.Fight,
        CrewTask.Fire => Duty.Hazard,
        CrewTask.Leak when goal.HullBreach => Duty.Breach,
        CrewTask.Rescue when goal.Target == bot && bot.IsMedic && CrewSenses.Frail(bot) => Duty.Casualty,
        CrewTask.Rescue when goal.Target != bot && (bot.IsMedic || goal.Target is Character { IsUnconscious: true }) => Duty.Casualty,
        CrewTask.Operate when goal.ReactorWork || goal.Order?.Option == "pumpout" => Duty.Hazard,
        CrewTask.Repair when goal.Target is Item { ConditionPercentage: < CriticalPercent } core && core.GetComponent<Reactor>() != null => Duty.Hazard,
        CrewTask.Respond when Invaded(bot, controller, goal) => Duty.Fight,
        CrewTask.Respond when bot.IsMechanic && goal.Target is Hull room && controller.Scene.Struck.ContainsKey(room) => Duty.Breach,
        CrewTask.Respond when bot.IsMedic && goal.Target is Hull ward && controller.Scene.Casualties.Contains(ward) => Duty.Casualty,
        _ when goal.Order != null => Duty.Order,
        CrewTask.Defend => bot.IsSecurity ? Duty.Guns : Duty.Relief,
        _ when goal.Sailing => Duty.Helm,
        CrewTask.Leak or CrewTask.Repair or CrewTask.Drain or CrewTask.Respond or CrewTask.Prune => Duty.Work,
        _ => Duty.Routine
    };

    private bool Admits(AICharacter bot, FlyCrewController controller, CrewGoal goal) => (Need(bot, controller, goal) & watch.Open) != 0;

    private static bool Invaded(AICharacter bot, FlyCrewController controller, CrewGoal goal) =>
        goal is { Task: CrewTask.Respond, Target: Hull room } && (bot.IsSecurity || Arms.Ready(bot)) &&
        (controller.Scene.Intrusions.Contains(room) || controller.Scene.Muster.Contested(room, bot, controller.Scene));

    private static bool Expert(AICharacter bot, CrewGoal goal) => goal.Task is CrewTask.Defend or CrewTask.Rescue && CrewSenses.Skilled(bot, goal);

    private bool Optional(AICharacter bot, CrewGoal goal) => goal.Spare || goal.Watching || goal is { Task: CrewTask.Respond, Strength: < CrewGoal.Volunteer } ||
        goal is { Task: CrewTask.Fire or CrewTask.Prune, Order: null } && CrewSenses.Frail(bot) || yielded.Contains(goal.Key);

    private bool Yields(AICharacter bot, FlyCrewController controller, CrewGoal goal, float distance, ulong update) => goal.Exclusive &&
        index.Bids.Ahead(goal.Job, bot.ID, distance / Foresight.WalkSpeed, Expert(bot, goal), update) is { } bidder &&
        Entity.FindEntityByID(bidder) is Character peer && controller.Scene.Hears(peer);

    private bool Pressing(AICharacter bot, FlyCrewController controller, CrewGoal candidate)
    {
        if (Goal is not { } held || candidate.Matches(held))
        {
            return false;
        }

        return candidate.Task switch
        {
            CrewTask.Safety => true,
            _ when candidate.Meltdown => true,
            CrewTask.DivingGear => held.Task == CrewTask.Operate,
            CrewTask.Retreat when held.Task == CrewTask.DivingGear => CrewSenses.Scorching(bot) != null,
            CrewTask.Retreat => held.Task != CrewTask.Fire || CrewSenses.Exposed(bot, controller) || CrewSenses.Frail(bot),
            CrewTask.Combat => held.Task != CrewTask.Retreat,
            CrewTask.Fetch or CrewTask.Follow or CrewTask.Wait when candidate.Order == null => held.Order == null &&
                (held.Maintenance || held.Spare || held.Task is CrewTask.Operate or CrewTask.Drain or CrewTask.Respond),
            CrewTask.Defend => !candidate.Watching && held is { Maintenance: true, Order: null } or { Spare: true } or { Watching: true },
            CrewTask.Respond when Invaded(bot, controller, candidate) => held.Maintenance,
            CrewTask.Operate when candidate.Sailing && candidate.Order == null => held is { Maintenance: true, Order: null },
            CrewTask.Leak => candidate.HullBreach && held.Maintenance && !held.HullBreach,
            CrewTask.Rescue => bot.IsMedic && held.Task != CrewTask.Rescue &&
                (held.Task != CrewTask.Fire || candidate.Target is Character { IsUnconscious: true }),
            CrewTask.Operate when candidate.ReactorWork && held.Stationed => !controller.Navigating,
            _ => candidate.Order != null && candidate.Order.ManualPriority > (held.Order?.ManualPriority ?? 0)
        };
    }

    private void Survey(AICharacter bot, FlyCrewController controller, ulong update)
    {
        goals.Clear();
        controller.Scene.RefreshWork(controller, update);
        CrewSenses.Observe(bot, controller, goals);
        if (controller.Ashore)
        {
            goals.RemoveAll(static goal => !Shore.Fits(goal));
        }

        foreach (CrewGoal goal in goals)
        {
            CrewCalls.Raise(bot, goal);
        }

        Discard(controller);
        yielded.Clear();
        foreach (CrewGoal goal in goals)
        {
            if (goal.Order == null && Yields(bot, controller, goal, Distance(bot, goal), update))
            {
                yielded.Add(goal.Key);
            }
        }

        if (watch.Sweeping)
        {
            CrewSenses.InspectRooms(bot, controller, goals, update, fought);
            Discard(controller);
        }

        if (goals.Exists(goal => !Optional(bot, goal)) || Goal is { } held && !Optional(bot, held) || phase != 0)
        {
            return;
        }

        if (controller.Scene.RepairSearch is { } since)
        {
            int known = goals.Count;
            CrewSenses.InspectRooms(bot, controller, goals, update, since);
            Discard(controller);
            if (goals.Count > known)
            {
                return;
            }

            controller.Scene.RepairSearch = null;
        }

        CrewSenses.ObserveIdle(bot, controller, goals, update);
        Discard(controller);
    }

    private void Discard(FlyCrewController controller) => goals.RemoveAll(goal =>
        controller.OnBoard && !controller.Aboard(goal.Target) || CoolingDown(goal) || controller.ClaimedByCrewmate(goal));

    private void Scan(AICharacter bot, FlyCrewController controller, Drives drives, ulong update)
    {
        cooldowns.RemoveAll(cooldown => cooldown.Until <= update);
        Survey(bot, controller, update);

        if (Goal is { } job)
        {
            int at = goals.FindIndex(goal => goal.Matches(job));
            if (at < 0)
            {
                goals.Add(job);
            }
            else
            {
                Goal = goals[at];
            }

            if (job.Exclusive)
            {
                index.Bids.Place(job.Job, bot.ID, controller.Acting ? 0f : Distance(bot, job) / Foresight.WalkSpeed, Expert(bot, job), update);
            }
        }

        var needs = Duty.None;
        foreach (CrewGoal goal in goals)
        {
            needs |= Need(bot, controller, goal);
        }

        if ((needs & Duty.Fight) != 0)
        {
            fought = update;
        }

        watch.Stand(needs, (update - stood) / 60f);
        stood = update;
        field.Clear();
        foreach (CrewGoal goal in goals)
        {
            if (Admits(bot, controller, goal) && !Redundant(bot, controller, goal))
            {
                float distance = Distance(bot, goal);
                field.Add((goal, Appeal(bot, controller, drives, goal, distance, update), distance));
            }
        }

        field.Sort((first, second) => second.Appeal.CompareTo(first.Appeal));
        if (field.Count > Foresight.Considered)
        {
            int kept = field.FindIndex(entry => entry.Goal.Matches(Goal));
            if (kept >= Foresight.Considered)
            {
                field[Foresight.Considered - 1] = field[kept];
            }

            field.RemoveRange(Foresight.Considered, field.Count - Foresight.Considered);
        }

        Offer(bot, controller, update);
    }

    private void Offer(AICharacter bot, FlyCrewController controller, ulong update)
    {
        Span<Prospect> prospects = stackalloc Prospect[Foresight.Considered];
        Span<float> shifts = stackalloc float[Foresight.Considered];
        shifts.Clear();
        for (int i = 0; i < field.Count; ++i)
        {
            prospects[i] = Imagine(bot, field[i].Goal, field[i].Appeal, field[i].Distance);
        }

        if (index.Foresight)
        {
            foresight.Advise(prospects[..field.Count], shifts[..field.Count]);
        }

        options.Clear();
        offers.Clear();
        for (int i = 0; i < field.Count; ++i)
        {
            CrewGoal goal = field[i].Goal;
            float strength = Math.Clamp(field[i].Appeal + (goal.Stationed || goal.Task == CrewTask.Pastime ? 0f : shifts[i]), 0.2f, 1f);
            if (goal.Task == CrewTask.Pastime && i < Deliberation.Span && !goal.Matches(Goal))
            {
                glances.Expose(goal.Key, Glance, update);
            }

            if (offers.TryAdd(goal.Key, goal))
            {
                options.Add(new Option(goal.Key, strength, goal.Target.WorldPosition.X < bot.WorldPosition.X,
                    Pressing(bot, controller, goal), goal.Cue));
            }
        }

        ulong holding = Goal is { } job && Admits(bot, controller, job) ? job.Key : 0;
        mind.Refresh(options, holding, contact.HasValue && Goal is { Stationed: false, Task: not CrewTask.Pastime }, update);
    }

    private bool Redundant(AICharacter bot, FlyCrewController controller, CrewGoal candidate)
    {
        if (!candidate.Maintenance || Goal is not { } current || candidate.Matches(current))
        {
            return false;
        }

        if (bot.CurrentHull is { } room)
        {
            controller.Scene.LastVisit[room] = null;
        }

        return current.Maintenance && Admits(bot, controller, current) &&
            !(current.Task == CrewTask.Repair && candidate.HullBreach) &&
            (candidate.Order == null || CrewGoal.SameOrder(candidate.Order, current.Order));
    }

    private float Appeal(AICharacter bot, FlyCrewController controller, Drives drives, CrewGoal goal, float distance, ulong update)
    {
        float appeal = goal.Strength / (1f + distance / 60f);
        if (goal.Idle && goal.Target is Entity target)
        {
            uint sample = unchecked((attention ^ target.ID) * 0x9e3779b9u);
            float preference = (sample >> 24) / 255f;
            appeal = goal.Task == CrewTask.Inspect
                ? goal.Strength - MathF.Min(distance / 300f, 0.1f) - preference * 0.08f
                : appeal * (0.82f + preference * 0.36f);
        }
        else if (goal.Task == CrewTask.Pastime)
        {
            float glimpsed = goal.Matches(Goal) ? 0f : glances.Of(goal.Key, update);
            appeal *= (1.15f - 0.3f * familiar.Of(goal.Cue, update)) * (1f - 0.3f * glimpsed);
        }

        appeal *= drives.Weigh(goal.Motive) * (controller.Scene.Leisure ? Ambition.Pull(bot, goal, drives.Alarm) : 1f);
        return Yields(bot, controller, goal, distance, update) ? appeal * Yield : appeal;
    }

    private bool CoolingDown(CrewGoal candidate)
    {
        foreach (var cooldown in cooldowns)
        {
            if (candidate.Matches(cooldown.Goal))
            {
                return true;
            }
        }

        return false;
    }
}
