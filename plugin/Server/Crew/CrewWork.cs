using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace FlyBrainTrauma;

internal readonly record struct CrewGoal(CrewTask Task, ISpatialEntity Target, float Strength, Order? Order = null)
{
    public bool Idle => Task is CrewTask.Inspect or CrewTask.Socialize or CrewTask.Check;
    public bool Maintenance => Task is CrewTask.Repair or CrewTask.Leak;
    public bool HullBreach => Task == CrewTask.Leak && Target is Gap { IsRoomToRoom: false };
    public bool CanResume => Maintenance || Task == CrewTask.Rescue;
    public bool ReactorWork => Task == CrewTask.Operate && Target is Item item && item.GetComponent<Reactor>() != null;
    public bool Urgent => Task is CrewTask.Safety or CrewTask.Oxygen or CrewTask.DivingGear or CrewTask.Fire or CrewTask.Leak or CrewTask.Repair or CrewTask.Rescue or
        CrewTask.Shutdown or CrewTask.Operate;

    public uint Cue
    {
        get
        {
            string feature = Target switch
            {
                Item item => item.Prefab.Identifier.Value,
                Character actor => actor.Info?.OriginalName ?? actor.SpeciesName.Value,
                Hull room => room.RoomName ?? room.DisplayName.Value,
                _ => ""
            };

            return unchecked(((uint)ToolBox.StringToInt(feature) << 4) | (1u + (uint)Task));
        }
    }
    public bool Matches(CrewGoal? other) => other is { } goal && Task == goal.Task && Target == goal.Target && Order == goal.Order;
}

internal sealed class CrewWork
{
    private const ulong ScanUpdates = 15;
    private const ulong RetryUpdates = 600;
    private const ulong VisitUpdates = 900;
    private const ulong RememberUpdates = 1800;
    private const float FocusGain = 0.08f;
    private readonly List<CrewGoal> goals = new();
    private readonly List<(CrewGoal Goal, ulong Until)> cooldowns = new();
    private CrewGoal? left;
    private CrewGoal? right;
    private ulong nextScan;
    private ulong visitUntil;
    private ulong presented;
    private ulong? waitingSince;
    private CrewGoal? fallback;
    private ulong? contact;
    private ulong sustainUntil;
    private ulong lastSeen;
    private readonly uint attention;
    private int phase;

    public CrewWork(ulong seed = 0)
    {
        attention = (uint)(seed ^ (seed >> 32));
        phase = (int)(attention % ScanUpdates);
    }


    public CrewGoal? Goal { get; private set; }
    public CrewGoal? Left => left;
    public CrewGoal? Right => right;
    private Experience cues;

    public void Stop(FlyCrewController controller)
    {
        controller.Drive(null, false);
        Goal = null;
        left = null;
        right = null;
        cues = default;
        waitingSince = null;
        fallback = null;
        contact = null;
        sustainUntil = 0;
        nextScan = 0;
        visitUntil = 0;
    }

    public CrewStimulus Sense(AICharacter bot, FlyCrewController controller, ulong update)
    {
        if (Goal is { } goal && (controller.Failed || controller.Finished || goal.Idle && update >= visitUntil ||
            !Pursue(bot, controller, goal, update)))
        {
            if (goal is { Task: CrewTask.Repair, Target: Item { Removed: false, IsFullCondition: true } repaired })
            {
                controller.Scene.Repaired.Add(repaired);
            }

            if (controller.Failed || goal.Idle || update - lastSeen > RememberUpdates)
            {
                cooldowns.Add((goal, update + RetryUpdates));
            }

            Stop(controller);
        }

        if (update >= nextScan)
        {
            Scan(bot, controller, update);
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

        bool competing = left.HasValue && right.HasValue;
        bool work = contact is { } start && Goal?.Task is not (CrewTask.Wait or CrewTask.Follow) &&
            CrewDrive.OfferContact(update - start, controller.Acting) &&
            (!controller.Acting || Goal is not { } job || CrewSenses.Perceived(bot, job));
        if (contact.HasValue && !competing)
        {
            return new CrewStimulus(0f, 0f, work, cues);
        }

        return new CrewStimulus(left?.Strength ?? 0f, right?.Strength ?? 0f, work, cues);
    }

    private bool Pursue(AICharacter bot, FlyCrewController controller, CrewGoal goal, ulong update)
    {
        if (goal.Order != null && !controller.Scene.Orders.Contains(goal.Order) || controller.OnBoard && !controller.Aboard(goal.Target))
        {
            return false;
        }

        if (goal.Task == CrewTask.DivingGear && controller.Acting)
        {
            return controller.OnBoard;
        }

        if (goal.CanResume && !CrewScene.Visible(bot, goal.Target))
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
        if (command.BrainId == 0 || !Walk.IsFresh(command, update) || command.Thrust > 0f ||
            Goal is { } active && controller.ClaimedByCrewmate(active))
        {
            Stop(controller);
            return;
        }

        int choice = CrewDrive.Choose(command, presented, update);
        CrewGoal? response = choice < 0 ? left : choice > 0 ? right : null;
        if (response == null && waitingSince is { } waiting && CrewDrive.Stalled(command, waiting, update))
        {
            response = fallback;
        }

        if (response is { } selected && !selected.Matches(Goal) && !controller.ClaimedByCrewmate(selected) &&
            CrewSenses.StillNeeded(bot, controller, selected))
        {
            Stop(controller);
            Goal = selected;
            lastSeen = update;

            if (selected.Maintenance && controller.Scene.RepairSearch == null)
            {
                controller.Scene.RepairSearch = update;
                controller.Scene.Repaired.Clear();
            }

            if (selected.Idle)
            {
                visitUntil = update + VisitUpdates;
            }
        }

        bool progressing = Goal is { CanResume: true } or { ReactorWork: true } or { Task: CrewTask.Oxygen or CrewTask.DivingGear or CrewTask.Fire };
        bool act = contact is { } since && CrewDrive.Sustain(command, since, update, controller.Acting, progressing, ref sustainUntil);
        if (!act && contact is { } reached && Goal is { } urgent && CanAssist(urgent, controller.Scene) &&
            CrewDrive.Stalled(command, Math.Max(reached, sustainUntil), update) && CrewSenses.StillNeeded(bot, controller, urgent))
        {
            act = true;
        }

        controller.Drive(Goal, act);
    }

    private static bool CanAssist(CrewGoal goal, CrewScene scene) =>
        goal.Urgent || goal.Task == CrewTask.Inspect && (scene.RepairSearch.HasValue || goal.Order != null);

    private void Scan(AICharacter bot, FlyCrewController controller, ulong update)
    {
        goals.Clear();
        controller.Scene.RefreshWork(controller, update);
        CrewSenses.Observe(bot, controller, goals);

        for (int i = cooldowns.Count - 1; i >= 0; --i)
        {
            if (cooldowns[i].Until <= update)
            {
                cooldowns.RemoveAt(i);
            }
        }

        int Priority(CrewGoal goal) => !controller.OnBoard ? 0 : goal.Task switch
        {
            CrewTask.Oxygen => 4,
            CrewTask.DivingGear or CrewTask.Shutdown => 3,
            CrewTask.Fire or CrewTask.Leak => 2,
            CrewTask.Rescue when bot.IsMedic => 2,
            CrewTask.Operate when goal.ReactorWork || goal.Order?.Option == "pumpout" => 2,
            CrewTask.Repair => 1,
            _ => 0
        };

        int priority = Goal is { } active ? Priority(active) : 0;
        CrewGoal? first = null;
        CrewGoal? second = null;
        foreach (CrewGoal candidate in goals)
        {
            Consider(candidate);
        }

        if (Goal is { } previous && priority > Priority(previous))
        {
            Stop(controller);
        }

        if (first is { Task: CrewTask.Oxygen })
        {
            if (Goal != null)
            {
                Stop(controller);
            }

            second = null;
        }
        else if (Goal is { Idle: true } && first.HasValue)
        {
            Stop(controller);
        }
        else if (Goal is null && first is null)
        {
            goals.Clear();
            if (phase != 0)
            {
                return;
            }

            if (controller.Scene.RepairSearch is { } since)
            {
                CrewSenses.InspectRooms(bot, controller, goals, update, since);

                foreach (CrewGoal candidate in goals)
                {
                    Consider(candidate);
                }

                if (first == null)
                {
                    controller.Scene.RepairSearch = null;
                }
            }

            if (first == null)
            {
                goals.Clear();
                CrewSenses.ObserveIdle(bot, controller, goals, update);

                foreach (CrewGoal candidate in goals)
                {
                    Consider(candidate);
                }
            }
        }

        void Consider(CrewGoal candidate)
        {
            if (controller.OnBoard && !controller.Aboard(candidate.Target) || CoolingDown(candidate) || controller.ClaimedByCrewmate(candidate))
            {
                return;
            }

            if (candidate.Maintenance && Goal is { } current && !candidate.Matches(current))
            {
                if (bot.CurrentHull is { } room)
                {
                    controller.Scene.LastVisit[room] = null;
                }

                if (current.Maintenance && Priority(candidate) <= Priority(current) && !(current.Task == CrewTask.Repair && candidate.HullBreach) &&
                    (candidate.Order == null || candidate.Order == current.Order))
                {
                    return;
                }
            }

            int rank = Priority(candidate);
            if (rank < priority)
            {
                return;
            }

            if (rank > priority)
            {
                priority = rank;
                first = null;
                second = null;
            }

            float distance = ConvertUnits.ToSimUnits(Vector2.Distance(bot.WorldPosition, candidate.Target.WorldPosition));
            float gain = candidate.Strength / (1f + distance / 60f);
            if (candidate.Idle && candidate.Target is Entity target)
            {
                uint sample = (attention ^ target.ID) * 0x9e3779b9u;
                float preference = (sample >> 24) / 255f;
                gain = candidate.Task == CrewTask.Inspect
                    ? candidate.Strength - MathF.Min(distance / 300f, 0.1f) - preference * 0.08f
                    : gain * (0.82f + preference * 0.36f);
            }

            var sensed = candidate with { Strength = Math.Clamp(gain, 0.2f, 1f) };
            if (candidate.Matches(Goal))
            {
                Goal = sensed;
            }
            else if (first is null || sensed.Strength > first.Value.Strength)
            {
                second = first;
                first = sensed;
            }
            else if (second is null || sensed.Strength > second.Value.Strength)
            {
                second = sensed;
            }
        }

        bool emergency = first is { Task: CrewTask.Safety or CrewTask.Shutdown } ||
            first is { HullBreach: true } && Goal is { Task: CrewTask.Repair } ||
            first is { ReactorWork: true } && Goal is { Task: CrewTask.Wait or CrewTask.Follow } && !controller.Navigating;

        fallback = null;
        if (Goal is { } incumbent)
        {
            second = incumbent.Task != CrewTask.Oxygen && first is { } challenger &&
                (emergency || challenger.Strength > incumbent.Strength + FocusGain) ? challenger : null;
            first = incumbent;

            if (emergency || second is { ReactorWork: true } || bot.IsMedic && second is { Task: CrewTask.Rescue })
            {
                fallback = second;
            }
        }
        else if (first is { } primary && CanAssist(primary, controller.Scene))
        {
            fallback = primary;
        }
        else if (second is { } alternate && CanAssist(alternate, controller.Scene))
        {
            fallback = alternate;
        }

        var beforeLeft = left;
        var beforeRight = right;
        bool firstLeft = first is { } cue && cue.Target.WorldPosition.X < bot.WorldPosition.X;
        left = firstLeft ? first : second;
        right = firstLeft ? second : first;

        if (fallback != null)
        {
            waitingSince ??= update;
        }
        else
        {
            waitingSince = null;
        }

        uint single = first?.Cue ?? 0;
        cues = second == null ? new Experience(single, single) : new Experience(left?.Cue ?? 0, right?.Cue ?? 0);
        if (left is { } l && !l.Matches(beforeLeft) || right is { } r && !r.Matches(beforeRight) ||
            left.HasValue != beforeLeft.HasValue || right.HasValue != beforeRight.HasValue)
        {
            presented = update;
        }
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
