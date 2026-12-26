using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;

namespace FlyBrainTrauma;

internal sealed partial class CrewWork
{
    private const int Remembered = 12;
    private readonly record struct Decision(string Job, ulong Began, ulong Ended, string Reason);

    private readonly Queue<Decision> past = new(Remembered);

    private void Remember(string reason)
    {
        if (past.Count == Remembered)
        {
            past.Dequeue();
        }

        past.Enqueue(new Decision(named, began, clock, reason.TrimEnd()));
    }

    public IEnumerable<string> History(ulong update)
    {
        foreach (var decision in past)
        {
            yield return $"  {(update - decision.Began) / 60f:0.0} s ago  {decision.Job} for {(decision.Ended - decision.Began) / 60f:0.0} s, {decision.Reason}";
        }

        if (Goal.HasValue)
        {
            yield return $"  now  {named} for {(update - began) / 60f:0.0} s";
        }
    }

    public IEnumerable<string> Offers(AICharacter bot, FlyCrewController controller, ulong update)
    {
        if (goals.Count == 0)
        {
            yield return "  nothing on offer";
            yield break;
        }

        yield return $"  {watch.Stage}, open to {watch.Open}";
        foreach (CrewGoal goal in goals.OrderByDescending(goal => Admits(bot, controller, goal)).ThenByDescending(goal => goal.Strength))
        {
            int at = field.FindIndex(entry => entry.Goal.Key == goal.Key);
            string side = goal.Key == mind.Left ? "left " : goal.Key == mind.Right ? "right" : "     ";
            string mark = goal.Matches(Goal) ? "*" : " ";
            string shown = "";
            foreach (Option option in mind.Field)
            {
                if (option.Key == goal.Key && at >= 0)
                {
                    shown = $"shown {option.Strength:0.00} (appeal {field[at].Appeal:0.00}, foresight {option.Strength - field[at].Appeal:+0.00;-0.00;0.00}){(option.Pressing ? ", can interrupt" : "")}";
                }
            }

            string hidden = shown.Length != 0 ? "" : yielded.Contains(goal.Key) ? "hidden, a crewmate is closer" :
                !Admits(bot, controller, goal) ? "hidden, something more serious comes first" : at < 0 ? "hidden, already on similar work" : "waiting for the next look";
            yield return $"{mark} {side} {Need(bot, controller, goal),-8}  {CrewBrain.Label(goal)}  {Distance(bot, goal):0} m  strength {goal.Strength:0.00}  {shown}{hidden}";
        }

        foreach (var (goal, until) in cooldowns)
        {
            yield return $"  resting {(until > update ? until - update : 0) / 60f:0} s  {CrewBrain.Label(goal)}";
        }
    }

    public string Deciding(ulong update)
    {
        string Name(ulong key) => Offered(key) is { } goal ? CrewBrain.Label(goal) : "nothing";
        if (mind.Left == 0 && mind.Right == 0)
        {
            return "not choosing";
        }

        if (mind.Holding && (mind.Left == 0 || mind.Right == 0))
        {
            return $"holding {Name(mind.Left != 0 ? mind.Left : mind.Right)}, nothing to weigh it against";
        }

        return $"left {Name(mind.Left)}, right {Name(mind.Right)}, evidence {mind.Evidence:+0.00;-0.00;0.00} of {mind.Limit(update):0.00}, {mind.Judged} already ruled on{(mind.Holding ? ", holding a job" : "")}";
    }
}

internal sealed partial class CrewBrain
{
    public static readonly string[] Views = ["offers", "brain", "senses", "body", "mood", "history"];

    public string Report(string view)
    {
        AICharacter crewmate = bot!;
        IEnumerable<string> lines = view switch
        {
            "offers" => work.Offers(crewmate, fly!, engine.UpdateIndex),
            "brain" => Thoughts(),
            "senses" => Senses(crewmate, fly!.Scene),
            "body" => Body(crewmate),
            "mood" => Mood(),
            _ => work.History(engine.UpdateIndex)
        };

        return $"{crewmate.Name} [{crewmate.Info.Job?.Prefab.Identifier}] {Job()}\n{string.Join("\n", lines)}";
    }

    public static string Label(CrewGoal goal) => goal.Task == CrewTask.Pastime ? $"{goal.Deed} {Pastimes.Name(goal)}" :
        $"{goal.Task} {Place(goal.Target)}{(goal.Order is { } order ? $" (ordered {order.Identifier})" : "")}";

    private static string Place(ISpatialEntity? target) => target switch
    {
        Item item => $"{item.Name} #{item.ID}",
        Character person => person.Name,
        Hull room => string.IsNullOrWhiteSpace(room.DisplayName?.Value) ? $"room #{room.ID}" : $"{room.DisplayName.Value} #{room.ID}",
        Gap gap => Breach(gap),
        Entity entity => $"#{entity.ID}",
        _ => "a position"
    };

    private static string Breach(Gap gap) => $"breach in {gap.FlowTargetHull?.DisplayName?.Value ?? "the hull"}" +
        (gap.ConnectedWall is { } wall ? $" (wall #{wall.ID}.{Array.FindIndex(wall.Sections, section => section.gap == gap)})" : $" #{gap.ID}");

    private static string List(IEnumerable<string> entries)
    {
        string joined = string.Join(", ", entries);
        return joined.Length == 0 ? "none" : joined;
    }

    private IEnumerable<string> Thoughts()
    {
        ulong update = engine.UpdateIndex;
        yield return $"  choice    {work.Deciding(update)}";
        yield return $"  motor     approach {latest.Approach:+0.000;-0.000;0.000}, act {latest.ActHz:0} Hz, thrust {latest.Thrust:0.00}, turn {latest.Turn:0.00}, giant fiber {giantFiberHz:0} Hz";
        yield return $"  last cue  left {LastInput.Left:x8}, right {LastInput.Right:x8}, reward {LastInput.Reward}, punishment {LastInput.Punishment}, freeze {LastInput.Freeze}";
        yield return $"  state     {Phase}, {CrewStream.Recovery(latest.Flags, brain!.Discharges)}, {speed:0.00}x game time, {BehindMs():0} ms behind, {latest.SliceSpikes} spikes last slice";
        yield return $"  memory    {History.Report()}";
        yield return $"  planning  {work.Outlook}";
    }

    private static IEnumerable<string> Senses(AICharacter crewmate, CrewScene scene)
    {
        string Rooms(IEnumerable<Hull> rooms) => List(rooms.Where(room => !room.Removed).Select(Place));
        yield return crewmate.CurrentHull is { } room
            ? $"  here      {Place(room)}, water {room.WaterPercentage:0}%, oxygen {room.OxygenPercentage:0}%, pressure {room.LethalPressure:0}, fires {room.FireSources.Count}{(scene.Threatened ? ", flooding threat" : "")}"
            : "  here      outside";
        yield return $"  sees      {List(scene.People.Where(other => CrewScene.Visible(crewmate, other)).Select(other => $"{other.Name}{(other.IsDead ? " (dead)" : other.IsUnconscious ? " (down)" : CrewSenses.CanThreaten(crewmate, other) ? " (hostile)" : "")}"))}";
        yield return $"  flooded   {Rooms(scene.Flooded)}";
        yield return $"  burning   {Rooms(scene.Burning)}";
        yield return $"  overgrown {Rooms(scene.Overgrown)}";
        yield return $"  struck    {Rooms(scene.Struck.Keys)}";
        yield return $"  warned    {Rooms(scene.Warned.Keys)}";
        yield return $"  casualty  {Rooms(scene.Casualties)}";
        yield return $"  leaks     {List(scene.Gaps.Where(gap => !gap.Removed && gap.ConnectedWall != null && gap.Open > 0f).Select(gap => $"{Place(gap)} {100f * gap.Open:0}%"))}";
        yield return $"  knows     {scene.Rooms.Count} rooms, {scene.Routes.Count} it can walk to, {scene.Items.Count} items nearby, {scene.Orders.Count} orders";
    }

    private IEnumerable<string> Body(AICharacter crewmate)
    {
        var suit = crewmate.Inventory?.AllItems.FirstOrDefault(item => item.HasTag(Tags.HeavyDivingGear) && crewmate.HasEquippedItem(item));
        var tank = suit?.ContainedItems.FirstOrDefault(item => item.HasTag(Tags.OxygenSource));
        string wounds = List(crewmate.CharacterHealth.GetAllAfflictions().Where(affliction => !affliction.Prefab.IsBuff && affliction.Strength >= 1f)
            .GroupBy(affliction => affliction.Prefab.Identifier).Select(kind => $"{kind.Key} {kind.Sum(affliction => affliction.Strength):0}"));
        yield return $"  health    {crewmate.Vitality:0} of {crewmate.MaxVitality:0}, oxygen {crewmate.Oxygen:0}, bleeding {crewmate.Bleeding:0.0}, stun {crewmate.CharacterHealth.Stun:0.0}{(crewmate.IsUnconscious ? ", unconscious" : "")}";
        yield return $"  wounds    {wounds}";
        yield return $"  holds     {List(crewmate.HeldItems.Select(item => item.Name))}, suit {(suit == null ? "none" : tank == null ? "without a tank" : $"with {tank.ConditionPercentage:0}% air")}";
        yield return $"  doing     {string.Join(" > ", Chain(fly!.ObjectiveManager.CurrentObjective))}";
        yield return fly.PathSteering?.CurrentPath is { } path
            ? $"  path      {(path.Unreachable ? "unreachable" : path.Finished ? "arrived" : $"step {path.CurrentIndex + 1} of {path.Nodes.Count}, next {Place(path.CurrentNode?.CurrentHull)}")}"
            : "  path      none";
        yield return $"  orders    {List((crewmate.CurrentOrders ?? []).Select(order => $"{order.Identifier} {order.Option} {Place(order.TargetSpatialEntity)}"))}";
        if (fly.Attacker is { } attacker)
        {
            yield return $"  attacker  {attacker.Name}";
        }
    }

    private static IEnumerable<string> Chain(AIObjective? objective)
    {
        if (objective == null)
        {
            yield return "nothing";
        }

        for (; objective != null; objective = objective.CurrentSubObjective)
        {
            yield return objective is IStaged staged ? $"{objective.Identifier.Value} [{staged.Stage}]" : objective.Identifier.Value;
        }
    }

    private IEnumerable<string> Mood()
    {
        yield return $"  born with  boldness {drives.Boldness:0.00}, curiosity {drives.Curiosity:0.00}, warmth {drives.Warmth:0.00}, diligence {drives.Diligence:0.00}";
        yield return $"  feeling    alarm {drives.Alarm:0.00}, fatigue {drives.Fatigue:0.00}, loneliness {drives.Solitude:0.00}, boredom {drives.Boredom:0.00}, hunger {drives.Hunger:0.00}, craving {drives.Craving:0.00}";
        if (Shop.Saving(bot!) is { } wish)
        {
            yield return $"  saving for {wish}";
        }

        if (FlyWallets.Aim(bot!) is { } aim)
        {
            yield return $"  hopes to   {Ambition.Describe(aim)}, {aim.Reached} of {aim.Goal}";
        }

        yield return $"  dreams     {(dream is { } memory ? $"of {memory.About}" : fly?.Asleep == true ? "nothing yet" : "awake")}, {diary.Count} memories of the day";

        yield return $"  leaning    {string.Join(", ", Enum.GetValues<Motive>().Select(motive => $"{motive.ToString().ToLowerInvariant()} x{drives.Weigh(motive):0.00}"))}";
    }
}
