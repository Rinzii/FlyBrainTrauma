using System;
using System.Collections.Generic;
using Barotrauma;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace FlyBrainTrauma;

internal readonly record struct CrewGoal(CrewTask Task, ISpatialEntity Target, float Strength, Order? Order = null)
{
    public bool Idle => Task is CrewTask.Inspect or CrewTask.Socialize or CrewTask.Check;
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
    private const float FocusGain = 0.08f;
    private readonly List<CrewGoal> goals = new();
    private readonly List<(CrewGoal Goal, ulong Until)> cooldowns = new();
    private CrewGoal? left;
    private CrewGoal? right;
    private ulong nextScan;
    private ulong visitUntil;
    private ulong presented;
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
            if (controller.Failed || goal.Idle || update - lastSeen > 1800)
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
        if (goal.Order != null && !controller.Scene.Orders.Contains(goal.Order))
        {
            return false;
        }

        if (goal is { Task: CrewTask.Repair, Target: Item { Removed: false } item } && !CrewScene.Visible(bot, item))
        {
            return controller.Acting && update - lastSeen <= 1800;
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
        if (response is { } selected && !selected.Matches(Goal) && !controller.ClaimedByCrewmate(selected) &&
            CrewSenses.StillNeeded(bot, controller, selected))
        {
            Stop(controller);
            Goal = selected;
            lastSeen = update;

            if (selected.Idle)
            {
                visitUntil = update + VisitUpdates;
            }
        }

        bool progressing = controller.Acting && Goal is { Task: CrewTask.Repair, Target: Item item } &&
            AIObjectiveRepairItem.IsRepairing(bot, item) && item.ConditionIncreasedRecently;
        bool act = contact is { } since && CrewDrive.Sustain(command, since, update, controller.Acting, progressing, ref sustainUntil);
        controller.Drive(Goal, act);
    }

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

        CrewGoal? first = null;
        CrewGoal? second = null;
        foreach (CrewGoal candidate in goals)
        {
            Consider(candidate);
        }

        if (Goal is { Idle: true } && first.HasValue)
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

            CrewSenses.ObserveIdle(bot, controller, goals, update);
            foreach (CrewGoal candidate in goals)
            {
                Consider(candidate);
            }
        }

        void Consider(CrewGoal candidate)
        {
            if (CoolingDown(candidate) || controller.ClaimedByCrewmate(candidate))
            {
                return;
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

        if (Goal is { } incumbent)
        {
            second = first is { } challenger && challenger.Strength > incumbent.Strength + FocusGain ? challenger : null;
            first = incumbent;
        }

        var beforeLeft = left;
        var beforeRight = right;
        bool firstLeft = first is { } cue && cue.Target.WorldPosition.X < bot.WorldPosition.X;
        left = firstLeft ? first : second;
        right = firstLeft ? second : first;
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
