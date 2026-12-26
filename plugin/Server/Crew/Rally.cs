using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace FlyBrainTrauma;

internal sealed class Rally(Character leader)
{
    private const double FadeSeconds = 30;
    private readonly Dictionary<Character, Hull> foes = new();
    private double called = Timing.TotalTime;
    private double seen = Timing.TotalTime;
    private bool won;

    public Character Leader { get; } = leader;
    public Character? Target { get; private set; }
    public bool Active => Timing.TotalTime - seen < FadeSeconds && CrewScene.Aware(Leader);
    public bool Fought => foes.Count > 0;
    public bool Charging { get; private set; }

    public bool Holds(Hull? room) => room != null && foes.ContainsValue(room);

    public bool Gathering(Character bot) => bot == Leader && !Charging && Fought && !Holds(bot.CurrentHull);

    public void Report(Character bot, CrewScene scene, List<Character> intruders)
    {
        foreach (Character foe in foes.Keys.ToArray())
        {
            if (foe.Removed || foe.IsDead || foes[foe] == bot.CurrentHull && !intruders.Contains(foe))
            {
                foes.Remove(foe);
                won = foe.IsDead;
            }
        }

        foreach (Character intruder in intruders)
        {
            if (intruder.CurrentHull is { } room)
            {
                foes[intruder] = room;
                seen = Timing.TotalTime;
            }
        }

        if (!Fought)
        {
            if (bot == Leader)
            {
                Muster.Say(bot, scene, won ? "That's the last of them. Good work, everyone!" : "Lost sight of them. Stay sharp!", "flybrainclear");
                seen = double.NegativeInfinity;
            }

            return;
        }

        if (intruders.Count > 0 && (Target == null || !foes.ContainsKey(Target)))
        {
            Target = intruders.MaxBy(static foe => Arms.Might(foe) / MathF.Max(1f, foe.Vitality));
            if (foes.Count > 1)
            {
                Muster.Say(bot, scene, $"Everyone on the {Target!.DisplayName} in {Muster.Name(Target.CurrentHull)}!", "flybraintarget");
            }
        }
    }

    public void Lead(AICharacter bot, FlyCrewController controller, bool engaged, List<CrewGoal> goals)
    {
        var scene = controller.Scene;
        bool arming = goals.Exists(static goal => goal is { Task: CrewTask.Fetch, Order: null });
        Hull front = foes.Values.MinBy(room => Vector2.DistanceSquared(room.WorldPosition, bot.WorldPosition))!;
        if (Charging && controller.Refuge != null)
        {
            Charging = false;
            called = Timing.TotalTime;
            Muster.Say(bot, scene, "Fall back! Regroup on me!", "flybrainregroup");
        }
        else if (!Charging && !arming && Odds.Strike(Muster.Chances(bot, scene, foes.Keys), Assembled(scene), (float)(Timing.TotalTime - called)))
        {
            Charging = true;
            Muster.Say(bot, scene, $"Stay together. We hit them in {Muster.Name(front)} now!", "flybraincharge");
        }

        if (engaged || arming)
        {
            return;
        }

        if (!Charging)
        {
            goals.RemoveAll(static goal => goal is { Task: CrewTask.Wait, Order: null });
            goals.Add(new(CrewTask.Wait, bot, 0.8f));
        }
        else
        {
            goals.Add(new(CrewTask.Respond, front, 0.85f));
        }
    }

    private bool Assembled(CrewScene scene) => scene.Heard.TrueForAll(peer => Muster.Hurt(peer) || Muster.Near(Leader, peer));
}
