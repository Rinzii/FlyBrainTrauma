using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Plugins;
using Microsoft.Xna.Framework;

namespace CrewProbe;

public sealed class CrewProbe : IBarotraumaPlugin
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private ISimpleHookService? hooks;
    private StreamWriter? trace;
    private StreamWriter? equipment;
    private AICharacter[] bots = [];
    private Item[] jobs = [];
    private readonly HashSet<Item> completed = new();
    private HudProbe? hud;
    private int expected;
    private AutoBindProbe? automatic;
    private int tick;
    private int limit;
    private string? script;
    private bool ReactorTest => script is "reactor" or "reactor-manual" or "reactor-signal";
    private bool PatrolTest => script is "patrol" or "patrol-order";
    private Reactor? reactor;
    private readonly Dictionary<JobPrefab, int> minimums = new();

    public void Init()
    {
        if (Environment.GetEnvironmentVariable("FBT_PROBE") is not { } path)
        {
            return;
        }

        script = Environment.GetEnvironmentVariable("FBT_BENCH_SCRIPT");
        if (script == "autobind")
        {
            automatic = new AutoBindProbe();
        }

        if (script == "hud")
        {
            hud = new HudProbe(path);
        }

        expected = int.Parse(Environment.GetEnvironmentVariable("FBT_BENCH_COUNT")!);
        limit = int.Parse(Environment.GetEnvironmentVariable("FBT_BENCH_TICKS")!);
        trace = new StreamWriter(new FileStream(path, FileMode.CreateNew));
        trace.WriteLine("tick,actor,seed,role,hull,x,y,vx,vy,dx,dy,left,right,goal,activity,acting,approach,act,escape,failed,finished,reward,punishment,held,objective");
        equipment = new StreamWriter(new FileStream(Path.ChangeExtension(path, "items.csv"), FileMode.CreateNew));
        equipment.WriteLine(ReactorTest
            ? "tick,item,mode,temperature,critical,power,manual,signal,operator,visible,reach"
            : "tick,item,prefab,hull,x,y,condition,fixer,visible,reach,full");
        hooks = PluginServiceProvider.GetService<ISimpleHookService>();
        hooks.RegisterHook<PluginOnPostUpdateDelegate>(After);
    }

    public void OnContentLoaded()
    {
        if (ReactorTest || PatrolTest || script is "pairrepairs" or "jobtest")
        {
            foreach (JobPrefab job in JobPrefab.Prefabs)
            {
                minimums.TryAdd(job, job.MinNumber);
                bool required = job.Identifier == "mechanic" || !ReactorTest && job.Identifier == "engineer";
                typeof(JobPrefab).GetProperty("MinNumber")!.SetValue(job, required ? 1 : 0);
            }
        }
    }

    private void RestoreJobs()
    {
        foreach (var (job, count) in minimums)
        {
            typeof(JobPrefab).GetProperty("MinNumber")!.SetValue(job, count);
        }

        minimums.Clear();
    }

    private static object Field(object source, string name) => source.GetType().GetField(name, Private)!.GetValue(source)!;
    private static object? Property(object source, string name) => source.GetType().GetProperty(name)!.GetValue(source);

    private static string Describe(object? goal)
    {
        if (goal == null)
        {
            return "";
        }

        return $"{Property(goal, "Task")}:{(Property(goal, "Target") as Entity)?.ID}";
    }

    private static string Csv(object? value) => '"' + value?.ToString()?.Replace("\"", "\"\"") + '"';

    private void Prepare(IDictionary bound)
    {
        RestoreJobs();
        bots = bound.Keys.Cast<AICharacter>().OrderByDescending(b => b.IsEngineer).ThenBy(b => b.IsMechanic).ThenBy(b => b.ID).ToArray();
        foreach (AICharacter bot in bots)
        {
            string inventory = string.Join(" ", bot.Inventory.AllItems.Select(i => i.Prefab.Identifier.Value));
            Console.WriteLine($"Crew probe {bot.ID} {bot.Info.Job.Prefab.Identifier}: {inventory}");
        }

        if (ReactorTest)
        {
            var bot = bots.Single();
            if (!bot.IsMechanic)
            {
                throw new InvalidOperationException("Expected a lone mechanic");
            }

            var item = Item.RepairableItems.First(i => i.Submarine == bot.Submarine && i.GetComponent<Reactor>() != null);
            reactor = item.GetComponent<Reactor>();
            bot.TeleportTo(new Vector2(item.WorldPosition.X, item.CurrentHull.WorldRect.Y - item.CurrentHull.Rect.Height + 105f));
            reactor.PowerOn = true;
            reactor.Temperature = 100f;
            if (script == "reactor-manual")
            {
                typeof(ReactorBase).GetProperty("LastUserWasPlayer")!.SetValue(reactor, true);
            }

            return;
        }

        if (!PatrolTest && script is not ("repairs" or "pairrepairs" or "jobtest"))
        {
            return;
        }

        if (script != "repairs" && !(bots[0].IsEngineer && bots[1].IsMechanic))
        {
            throw new InvalidOperationException("Expected engineer and mechanic");
        }

        var eligible = Item.RepairableItems.Where(i => i.Submarine == bots[0].Submarine && i.CurrentHull != null &&
            i.ParentInventory == null && !i.HasTag(Tags.Ballast) && i.CurrentHull.WaterPercentage < 5 &&
            bots.All(b => i.IsInteractable(b) && !i.IgnoreByAI(b))).OrderByDescending(i => i.CurrentHull.Rect.Width).ThenBy(i => i.ID);

        if (PatrolTest)
        {
            var start = eligible.First(i => i.CurrentHull.RoomName == "roomname.junctioncompartment").CurrentHull.WorldRect;
            for (int i = 0; i < bots.Length; ++i)
            {
                bots[i].TeleportTo(new Vector2(start.Center.X + i * 80 - 40, start.Y - start.Height + 105f));
            }

            jobs = [
                eligible.First(i => i.Prefab.Identifier == "supercapacitor"),
                eligible.First(i => i.Prefab.Identifier == "smallpump" && i.CurrentHull.RoomName == "roomname.engineroom")
            ];

            foreach (var item in jobs)
            {
                item.Condition = 0.6f * item.MaxCondition;
            }

            if (script == "patrol-order")
            {
                var order = OrderPrefab.Prefabs["repairsystems"].CreateInstance(OrderPrefab.OrderTargetType.Entity, bots[1])
                    .WithManualPriority(CharacterInfo.HighestManualOrderPriority);
                bots[0].SetOrder(order, isNewOrder: true, speak: false);
                Console.WriteLine($"Crew probe order received {bots[0].CurrentOrders.Contains(order)}, hears {bots[0].CanHearCharacter(bots[1])}");
            }

            return;
        }

        var mechanical = eligible.First(i => i.GetComponent<Barotrauma.Items.Components.Pump>() != null);
        var electrical = eligible.First(i => i.Prefab.Identifier == "junctionbox" && i.CurrentHull != mechanical.CurrentHull);
        jobs = [electrical, mechanical];

        for (int i = 0; i < jobs.Length; ++i)
        {
            var item = jobs[i];
            var room = item.CurrentHull.WorldRect;
            float distance = script == "jobtest" ? 32f : 160f;
            float x = item.WorldPosition.X + (item.WorldPosition.X < room.Center.X ? distance : -distance);
            bots[i].TeleportTo(new Vector2(Math.Clamp(x, room.Left + 40, room.Right - 40), room.Y - room.Height + 105f));
            if (script != "jobtest")
            {
                item.Condition = 0.25f * item.MaxCondition;
                Console.WriteLine($"Crew probe damage {item.ID} {item.Prefab.Identifier} room {item.CurrentHull.ID} near {bots[i].ID}");
            }
        }

        if (script == "jobtest")
        {
            var original = Item.RepairableItems.ToDictionary(item => item, item => item.Condition);
            Debug("jobs");
            Debug("jobtest all");
            Debug("jobs");
            var changed = original.Keys.Where(item => item.Condition < original[item]).ToArray();
            Debug("undo");
            Debug("jobs");
            if (changed.Length is < 1 or > 2 || original.Any(pair => pair.Key.Condition != pair.Value))
            {
                throw new InvalidOperationException($"Job test changed {changed.Length} items or failed to undo");
            }

            Console.WriteLine($"Crew probe undo restored {changed.Length} items");
            Debug("jobtest all");
            jobs = original.Keys.Where(item => item.Condition < original[item]).ToArray();
            if (jobs.Length is < 1 or > 2)
            {
                throw new InvalidOperationException($"Second job test changed {jobs.Length} items");
            }
        }
    }

    private void Debug(string command)
    {
        Console.WriteLine($"Crew probe tick {tick}: fbt debug {command}");
        typeof(JobPrefab).Assembly.GetType("Barotrauma.DebugConsole")!.GetMethod("ExecuteCommand")!.Invoke(null, [$"fbt debug {command}"]);
    }

    private void After(float deltaTime)
    {
        if (trace == null || GameMain.GameSession is not { IsRunning: true, RoundEnding: false })
        {
            return;
        }

        try
        {
            var read = AppDomain.CurrentDomain.GetData("FlyBrainTrauma.Readout") as Func<float[]?>;
            if (read?.Target == null || Field(read.Target, "brains") is not IDictionary bound ||
                (automatic == null || tick == 0) && bound.Count != expected)
            {
                if (bots.Length != 0)
                {
                    Seal("binding lost");
                }

                return;
            }

            if (bots.Length == 0)
            {
                if ((ReactorTest || script == "jobtest") && bound.Values.Cast<object>().Any(brain => (bool)Property(Property(brain, "History")!, "Loading")!))
                {
                    return;
                }

                Prepare(bound);
            }

            ++tick;

            if (script == "patrol-order" && tick is 2 or 60)
            {
                var scene = Property(bots[0].AIController, "Scene")!;
                var heard = (List<Order>)Property(scene, "Orders")!;
                Console.WriteLine($"Crew probe tick {tick}: game orders {bots[0].CurrentOrders.Count}, heard {heard.Count}");
            }

            hud?.Record(tick, read.Target, bots);
            automatic?.Update(tick, bound, bots[0]);

            if (script == "jobtest" && (tick == 120 || tick == limit))
            {
                Debug("jobs");
            }

            if (reactor != null)
            {
                var item = reactor.Item;
                if (script == "reactor-signal" && tick % 20 == 1)
                {
                    reactor.ReceiveSignal(new Signal { value = "0" }, item.Connections.First(c => c.Name == "set_fissionrate"));
                }

                bool visible = ISpatialEntity.CheckVisibility(item, bots[0], seeThroughWindows: false);
                bool reach = bots[0].CanInteractWith(item, checkLinked: false);
                equipment!.WriteLine(FormattableString.Invariant($"{tick},{item.ID},{script},{reactor.Temperature:F2},{reactor.TemperatureCritical},{reactor.PowerOn},{reactor.LastUserWasPlayer},{reactor.CurrentlyControlledBySignals},{reactor.LastAIUser?.ID},{visible},{reach}"));
            }

            bool checkpoint = ReactorTest || PatrolTest || tick == 1 || tick % 6 == 0 || tick == limit;
            foreach (AICharacter bot in bots)
            {
                var brain = bound[bot]!;
                var input = Property(brain, "LastInput")!;
                var reward = (uint)Property(input, "Reward")!;
                var punishment = (uint)Property(input, "Punishment")!;
                var ai = bot.AIController;
                bool failed = (bool)Property(ai, "Failed")!;
                bool finished = (bool)Property(ai, "Finished")!;
                if (!checkpoint && !failed && !finished && reward == 0 && punishment == 0)
                {
                    continue;
                }

                var work = Field(brain, "work");
                var command = Field(brain, "latest");
                float approach = (float)command.GetType().GetField("Approach")!.GetValue(command)!;
                float act = (float)command.GetType().GetField("ActHz")!.GetValue(command)!;
                Vector2 v = bot.AnimController.Collider.LinearVelocity;
                Vector2 d = bot.AnimController.TargetMovement;
                string hands = string.Join(" ", bot.HeldItems.Select(i => i.Prefab.Identifier.Value));
                string failure = failed ? Property(ai, "Failure")?.ToString() ?? "failed" : "";
                var objective = ((HumanAIController)ai).ObjectiveManager.CurrentObjective?.Identifier;
                trace.WriteLine(FormattableString.Invariant($"{tick},{bot.ID},{Field(brain, "seed")},{bot.Info.Job.Prefab.Identifier},{bot.CurrentHull?.ID},{bot.Position.X:F1},{bot.Position.Y:F1},{v.X:F2},{v.Y:F2},{d.X:F2},{d.Y:F2},{Describe(Property(work, "Left"))},{Describe(Property(work, "Right"))},{Describe(Property(work, "Goal"))},{Csv(Property(ai, "Activity"))},{Property(ai, "Acting")},{approach:F3},{act:F1},{Field(brain, "walking"):F2},{Csv(failure)},{finished},{reward},{punishment},{hands},{Csv(objective)}"));
            }

            foreach (var item in jobs)
            {
                bool reachedFull = item.IsFullCondition && completed.Add(item);
                if (checkpoint || reachedFull)
                {
                    var fixer = item.Repairables.Select(r => r.CurrentFixer).FirstOrDefault(c => c != null);
                    string visible = string.Join(" ", bots.Where(b => ISpatialEntity.CheckVisibility(item, b, seeThroughWindows: false)).Select(b => b.ID));
                    string reach = string.Join(" ", bots.Where(b => b.CanInteractWith(item, checkLinked: false)).Select(b => b.ID));
                    equipment!.WriteLine(FormattableString.Invariant($"{tick},{item.ID},{item.Prefab.Identifier},{item.CurrentHull.ID},{item.Position.X:F1},{item.Position.Y:F1},{item.ConditionPercentage:F2},{fixer?.ID},{visible},{reach},{item.IsFullCondition}"));
                }
            }

            if (tick >= limit)
            {
                if (script == "jobtest")
                {
                    Debug("undo");
                    Debug("jobs");
                }

                Seal("complete");
            }
        }
        catch (Exception error)
        {
            Console.WriteLine($"Crew probe error {error}");
            Seal("failed");
        }
    }

    private void Seal(string status)
    {
        hud?.Dispose();
        hud = null;
        trace!.Dispose();
        trace = null;
        equipment!.Dispose();
        Console.WriteLine($"FBT measurement sealed {tick} crew ticks {status}");
    }

    public void Dispose()
    {
        RestoreJobs();
        hooks?.DeregisterHook<PluginOnPostUpdateDelegate>(After);
        hud?.Dispose();
        trace?.Dispose();
        equipment?.Dispose();
    }
}
