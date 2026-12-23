using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using Barotrauma;
using Barotrauma.Plugins;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace LadderProbe;

public sealed class LadderProbe : IBarotraumaPlugin
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    private ISimpleHookService? hooks;
    private StreamWriter? trace;
    private int tick;
    private int limit;
    private AICharacter? bot;
    private Item? ladder;
    private Hull? destination;
    private object? brain;
    private string scenario = "";
    private bool interrupted;

    public void Init()
    {
        if (Environment.GetEnvironmentVariable("FBT_PROBE") is not { } path)
        {
            return;
        }

        scenario = Environment.GetEnvironmentVariable("FBT_LADDER") ?? "up";
        limit = int.Parse(Environment.GetEnvironmentVariable("FBT_BENCH_TICKS")!);
        trace = new StreamWriter(new FileStream(path, FileMode.CreateNew));
        trace.WriteLine("tick,hull,target,goal,climbing,feet,center,floor,x,vx,vy,dx,dy,ground,ladder,node,node_y,next,activity");
        hooks = PluginServiceProvider.GetService<ISimpleHookService>();
        hooks.RegisterHook<PluginOnPostUpdateDelegate>(After);
    }

    public void OnContentLoaded()
    {
    }

    private static object Read(object source, string name) => source.GetType().GetField(name, Private)!.GetValue(source)!;

    private void SetGoal()
    {
        var work = Read(brain!, "work");
        var drive = work.GetType();
        drive.GetMethod("Stop")!.Invoke(work, [bot!.AIController]);
        var goal = drive.Assembly.GetType("FlyBrainTrauma.CrewGoal")!;
        var task = Enum.Parse(drive.Assembly.GetType("FlyBrainTrauma.CrewTask")!, "Inspect");
        var inspect = Activator.CreateInstance(goal, task, destination, 0.65f, null);
        drive.GetProperty("Goal")!.SetValue(work, inspect);
        drive.GetField("visitUntil", Private)!.SetValue(work, ulong.MaxValue);
    }

    private void After(float dt)
    {
        if (trace == null || GameMain.GameSession is not { IsRunning: true, RoundEnding: false })
        {
            return;
        }

        if (bot == null)
        {
            var read = AppDomain.CurrentDomain.GetData("FlyBrainTrauma.Readout") as Func<float[]?>;
            if (read?.Target == null || Read(read.Target, "brains") is not IDictionary bound || bound.Count == 0)
            {
                return;
            }

            bot = bound.Keys.Cast<AICharacter>().First();
            brain = bound[bot];
            ladder = Item.ItemList.Where(i => i.Submarine == bot.Submarine && i.IsLadder).MaxBy(i => i.Rect.Height)!;
            var shaft = ladder.WorldRect;
            float x = shaft.Center.X;
            var decks = Hull.HullList.Where(h => h.Submarine == bot.Submarine && h.WorldRect.Left < x && h.WorldRect.Right > x &&
                h.WorldRect.Y > shaft.Y - shaft.Height && h.WorldRect.Y - h.Rect.Height < shaft.Y).OrderBy(h => h.WorldPosition.Y).ToList();
            int start = scenario == "down" ? decks.Count - 1 : 0;
            int finish = scenario == "through" ? decks.Count - 1 : 1;
            destination = decks[finish];
            var room = decks[start];
            bot.TeleportTo(new Vector2(x - 70f, room.WorldRect.Y - room.Rect.Height + 105f));
            Console.WriteLine($"Ladder {scenario}, {ladder.ID}, {room.ID} to {destination.ID} via {decks.Count} decks");
        }

        if (++tick == 6 && scenario != "auto")
        {
            SetGoal();
        }

        var body = bot.AnimController;
        if (scenario == "interrupt" && !interrupted && bot.IsClimbing && bot.CurrentHull == destination)
        {
            interrupted = true;
            SetGoal();
            Console.WriteLine($"Reissued inspection at tick {tick}");
        }

        var path = ((HumanAIController)bot.AIController).PathSteering.CurrentPath;
        var work = Read(brain!, "work");
        var current = work.GetType().GetProperty("Goal")!.GetValue(work);
        var target = current?.GetType().GetProperty("Target")!.GetValue(current) as Entity;
        var action = bot.AIController.GetType().GetProperty("Activity")?.GetValue(bot.AIController);
        float deck = destination!.Rect.Y - destination.Rect.Height;
        float feet = ConvertUnits.ToDisplayUnits(body.GetColliderBottom().Y) - deck;
        float floor = ConvertUnits.ToDisplayUnits(body.FloorY) - deck;
        trace.WriteLine(FormattableString.Invariant($"{tick},{bot.CurrentHull?.ID},{destination.ID},{target?.ID},{bot.IsClimbing},{feet:F2},{bot.Position.Y - deck:F2},{floor:F2},{bot.Position.X - ladder!.Position.X:F2},{body.Collider.LinearVelocity.X:F2},{body.Collider.LinearVelocity.Y:F2},{body.TargetMovement.X:F2},{body.TargetMovement.Y:F2},{body.OnGround},{bot.SelectedSecondaryItem?.ID},{path?.CurrentNode?.ID},{path?.CurrentNode?.Position.Y - deck:F1},{path?.NextNode?.ID},{action}"));

        if (tick >= limit)
        {
            trace.Dispose();
            trace = null;
            Console.WriteLine($"FBT measurement sealed {tick} ladder ticks");
        }
    }

    public void Dispose()
    {
        hooks?.DeregisterHook<PluginOnPostUpdateDelegate>(After);
        trace?.Dispose();
    }
}
