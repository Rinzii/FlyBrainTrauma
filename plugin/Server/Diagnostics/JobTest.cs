using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace FlyBrainTrauma;

internal sealed class JobTest
{
    public const string Help = "fbt debug hud, <jobs|offers|brain|senses|body|mood|history> [name|all], brain reset <name|all>, measure [name|all], jobtest [name|all] (slightly damage up to two nearby devices), undo";

    private readonly record struct Fault(Item Device, float Before, float Applied, float Maximum);

    private readonly List<Fault> faults = new(2);

    public void Clear() => faults.Clear();

    public string Report()
    {
        if (faults.Count == 0)
        {
            return "";
        }

        var lines = new List<string>(faults.Count);
        foreach (var fault in faults)
        {
            Item item = fault.Device;
            if (item.Removed)
            {
                lines.Add($"Test device #{item.ID} removed");
                continue;
            }

            string fixer = item.Repairables.Find(r => r.CurrentFixer != null)?.CurrentFixer?.Name ?? "none";
            lines.Add($"Test {item.Name} #{item.ID} in {item.CurrentHull?.DisplayName.Value}, " +
                $"{100f * fault.Before / fault.Maximum:0.0}% to {100f * fault.Applied / fault.Maximum:0.0}%, now {item.ConditionPercentage:0.0}%, fixer {fixer}");
        }

        return string.Join("\n", lines);
    }

    public string Start(List<AICharacter> selected, Dictionary<AICharacter, CrewBrain> brains)
    {
        if (GameMain.GameSession is not { IsRunning: true, RoundEnding: false })
        {
            return "Start a round first.";
        }

        if (faults.Exists(f => !f.Device.Removed && !f.Device.IsFullCondition))
        {
            return $"A test is still open. Use fbt debug jobs or fbt debug undo.\n{Report()}";
        }

        faults.Clear();
        TryFault("electrical");
        TryFault("mechanical");
        if (faults.Count == 0)
        {
            return "Nothing changed. Put an active bound engineer near a healthy visible junction box or a mechanic near a dry non-ballast pump.";
        }

        foreach (var bot in selected)
        {
            brains[bot].Measure();
        }

        return $"{Report()}\nUse fbt debug jobs to check progress or fbt debug undo to restore untouched test damage.";

        void TryFault(string skill)
        {
            Item? chosen = null;
            float closest = 800f * 800f;
            float condition = 0f;
            foreach (var bot in selected)
            {
                if (!(skill == "electrical" ? bot.IsEngineer : bot.IsMechanic) || !bot.IsOnPlayerTeam ||
                    !CrewScene.Aware(bot) || bot.Submarine == null || bot.Submarine.TeamID != bot.TeamID ||
                    brains[bot].Muted || brains[bot].History.Loading || brains[bot].History.Blocked)
                {
                    continue;
                }

                foreach (var item in Item.RepairableItems)
                {
                    if (item.Removed || item.Submarine != bot.Submarine || item.ParentInventory != null ||
                        item.CurrentHull is not { WaterPercentage: < 5f, LethalPressure: <= 0f, FireSources.Count: 0 } ||
                        item.Indestructible || item.HasTag(Tags.Ballast) || item.MaxRepairConditionMultiplier <= 0f ||
                        item.Repairables.Exists(r => r.CurrentFixer != null) || !CrewSenses.Requires(item, skill))
                    {
                        continue;
                    }

                    bool allowed = skill == "electrical"
                        ? item.Prefab.Identifier.Value is "junctionbox" or "supercapacitor" or "battery"
                        : item.Prefab.Identifier.Value is "smallpump" or "pump" && item.GetComponent<Pump>() is { FlowPercentage: <= 0f };
                    float distance = Vector2.DistanceSquared(bot.WorldPosition, item.WorldPosition);
                    if (!allowed || distance >= closest || !item.IsInteractable(bot) || item.IgnoreByAI(bot) ||
                        item.IsClaimedByBallastFlora || !CrewScene.Visible(bot, item) || !AIObjectiveRepairItems.NearlyFullCondition(item) ||
                        Character.CharacterList.Any(c => c.SelectedItem == item))
                    {
                        continue;
                    }

                    float threshold = item.Repairables.Max(r => r.RepairThreshold);
                    float after = item.MaxCondition * (threshold - 0.5f) / (100f * item.MaxRepairConditionMultiplier);
                    if (after < item.MaxCondition * 0.75f || after >= item.Condition)
                    {
                        continue;
                    }

                    chosen = item;
                    closest = distance;
                    condition = after;
                }
            }

            if (chosen == null)
            {
                return;
            }

            float before = chosen.Condition;
            chosen.Condition = condition;
            if (chosen.Condition < before)
            {
                faults.Add(new Fault(chosen, before, chosen.Condition, chosen.MaxCondition));
            }
        }
    }

    public string Undo()
    {
        if (faults.Count == 0)
        {
            return "No job test is open.";
        }

        var lines = new List<string>(faults.Count);
        foreach (var fault in faults)
        {
            Item item = fault.Device;
            if (item.Removed || item.MaxCondition != fault.Maximum || item.Condition != fault.Applied ||
                item.Repairables.Exists(r => r.CurrentFixer != null))
            {
                lines.Add($"Left #{item.ID} alone (changed, removed or being repaired).");
                continue;
            }

            item.Condition = fault.Before;
            lines.Add($"Restored {item.Name} #{item.ID} to {item.ConditionPercentage:0.0}%.");
        }

        Clear();
        return string.Join("\n", lines);
    }
}
