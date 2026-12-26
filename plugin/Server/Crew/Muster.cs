using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Networking;
using Microsoft.Xna.Framework;

namespace FlyBrainTrauma;

internal sealed class Muster
{
    private const double BreachSeconds = 60;
    private const float RepeatSeconds = 12f;
    private const float Formation = 600f;
    private const float Guard = 0.7f;
    private const int Guards = 2;
    private readonly List<Rally> rallies = new();
    private readonly Dictionary<Hull, (Character Caller, double Until)> breaches = new();

    public Character? Leader(Character bot, CrewScene scene) => Rally(bot, scene)?.Leader;

    public bool Holds(Hull room, Character bot, CrewScene scene) => Rally(bot, scene)?.Holds(room) == true;

    public bool Contested(Hull room, Character bot, CrewScene scene) => Breached(room, bot, scene) || Holds(room, bot, scene);

    public bool Stirred(Character bot, CrewScene scene) => Rally(bot, scene) != null || breaches.Keys.Any(room => Breached(room, bot, scene));

    public bool Posted(Character bot, CrewScene scene) => Rally(bot, scene)?.Gathering(bot) == true ||
        bot.CurrentHull is { } room && Breached(room, bot, scene) && !Holds(room, bot, scene);

    public static float Chances(Character bot, CrewScene scene, IEnumerable<Character> against) => Odds.Share(Arms.Might(bot) + scene.People.Where(peer =>
        peer != bot && peer.TeamID == bot.TeamID && peer.IsHuman && CrewScene.Aware(peer) && Near(bot, peer)).Sum(Arms.Might), against.Sum(Arms.Might));

    public static bool Near(Character bot, Character peer) => Vector2.DistanceSquared(peer.WorldPosition, bot.WorldPosition) < Formation * Formation;

    public static bool Hurt(Character person) => !CrewScene.Aware(person) || person.Vitality < person.MaxVitality * 0.5f;

    public static string Name(Hull? room) => string.IsNullOrWhiteSpace(room?.DisplayName?.Value) ? "the next room" : room.DisplayName.Value;

    public static void Say(Character bot, CrewScene scene, string line, string id) =>
        Speak(bot, line, id, scene.Heard.TrueForAll(peer => Near(bot, peer)) ? ChatMessageType.Default : null);

    public void Clear()
    {
        rallies.Clear();
        breaches.Clear();
    }

    public void Breach(Character bot, Hull room)
    {
        if (!breaches.TryGetValue(room, out var known) || Timing.TotalTime >= known.Until || !CrewScene.Aware(known.Caller))
        {
            Speak(bot, $"Something's chewing through the hull at {Name(room)}! Get guns there and cover the welders!", "flybrainbreach", null);
            breaches[room] = (bot, Timing.TotalTime + BreachSeconds);
        }
    }

    public void Observe(AICharacter bot, FlyCrewController controller, List<Character> intruders)
    {
        var scene = controller.Scene;
        rallies.RemoveAll(static rally => !rally.Active);
        if (Rally(bot, scene) is { } joined)
        {
            joined.Report(bot, scene, intruders);
        }
        else if (intruders.Count > 0 && scene.Heard.Count > 0 && Chances(bot, scene, intruders) < Odds.Even)
        {
            Call(bot, scene, intruders);
        }
    }

    public float Focus(Character foe, AICharacter bot, FlyCrewController controller)
    {
        int helping = controller.Scene.People.Count(peer => peer != bot && peer.AIController is FlyCrewController mate &&
            (mate.Quarry == foe || mate.Attacker == foe) && CrewScene.Visible(bot, peer));
        return MathF.Min(0.15f, (Rally(bot, controller.Scene)?.Target == foe ? 0.1f : 0f) + (controller.Attacker == foe ? 0.1f : 0f) + 0.05f * helping);
    }

    public void Offer(AICharacter bot, FlyCrewController controller, List<Character> intruders, List<CrewGoal> goals)
    {
        if (Arms.Ready(bot))
        {
            foreach (Hull room in breaches.Keys)
            {
                if (Breached(room, bot, controller.Scene) && room.Submarine == bot.Submarine &&
                    (room == bot.CurrentHull || controller.Scene.Heard.Count(peer => peer.CurrentHull == room && Arms.Ready(peer) && !Hurt(peer)) < Guards))
                {
                    Cover(bot, room, goals);
                }
            }
        }

        if (Rally(bot, controller.Scene) is not { Fought: true } rally)
        {
            return;
        }

        bool engaged = intruders.Count > 0;
        if (rally.Leader == bot)
        {
            rally.Lead(bot, controller, engaged, goals);
        }
        else if (!engaged || !rally.Charging && !Near(bot, rally.Leader))
        {
            goals.Add(new(CrewTask.Follow, rally.Leader, Arms.Ready(bot) ? 0.8f : 0.6f));
        }
    }

    private Rally? Rally(Character bot, CrewScene scene) => rallies.Find(rally => rally.Active && (rally.Leader == bot || scene.Hears(rally.Leader)));

    public bool Breached(Hull? room, Character bot, CrewScene scene) => room != null && breaches.TryGetValue(room, out var breach) && !room.Removed &&
        Timing.TotalTime < breach.Until && (breach.Caller == bot || scene.Hears(breach.Caller));

    private void Call(AICharacter bot, CrewScene scene, List<Character> intruders)
    {
        Character leader = scene.Heard.Where(static peer => peer.AIController is FlyCrewController && !Hurt(peer)).Append(bot).MaxBy(Arms.Might)!;
        string pack = string.Join(" and ", intruders.GroupBy(static foe => foe.DisplayName)
            .Select(static kind => kind.Count() == 1 ? $"a {kind.Key}" : $"{kind.Count()} {kind.Key}s"));
        Speak(bot, $"I've got {pack} in {Name(intruders[0].CurrentHull)}! Grab a weapon and form up on {(leader == bot ? "me" : leader.Name)}!", "flybrainmuster", null);
        var rally = new Rally(leader);
        rallies.Add(rally);
        rally.Report(bot, scene, intruders);
    }

    private static void Cover(Character bot, Hull room, List<CrewGoal> goals)
    {
        if (room == bot.CurrentHull)
        {
            goals.Add(new(CrewTask.Wait, bot, Guard));
            return;
        }

        int at = goals.FindIndex(goal => goal.Task == CrewTask.Respond && goal.Target == room);
        if (at < 0)
        {
            goals.Add(new(CrewTask.Respond, room, Guard));
        }
        else if (goals[at].Strength < Guard)
        {
            goals[at] = goals[at] with { Strength = Guard };
        }
    }

    private static void Speak(Character bot, string line, string id, ChatMessageType? how) =>
        bot.Speak(line, how, identifier: id.ToIdentifier(), minDurationBetweenSimilar: RepeatSeconds);
}
