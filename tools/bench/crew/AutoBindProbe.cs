using System;
using System.Collections;
using System.Linq;
using Barotrauma;

namespace CrewProbe;

internal sealed class AutoBindProbe
{
    private AICharacter? first;
    private AICharacter? second;
    private AICharacter? outside;
    private AICharacter? player;
    private object? original;
    private int delay;

    private static AICharacter Create(AICharacter crew, string name, bool remote = false)
    {
        var info = new CharacterInfo("human".ToIdentifier(), name, jobOrJobPrefab: JobPrefab.Prefabs.First(p => p.Identifier == "assistant"));
        var bot = (AICharacter)Character.Create(info, crew.WorldPosition, name, isRemotePlayer: remote);
        bot.TeamID = CharacterTeamType.Team1;

        if (GameSession.GetSessionCrewCharacters(CharacterType.Bot).Contains(bot))
        {
            throw new InvalidOperationException("Fixture is on the crew roster");
        }

        return bot;
    }

    private static void Command(string command)
    {
        typeof(JobPrefab).Assembly.GetType("Barotrauma.DebugConsole")!.GetMethod("ExecuteCommand")!.Invoke(null, [$"fbt {command}"]);
    }

    public void Update(int tick, IDictionary bound, AICharacter crew)
    {
        if (tick == 12)
        {
            first = Create(crew, "LateArrival");
            player = Create(crew, "PlayerProxy", true);
        }

        if (player != null && bound.Contains(player))
        {
            throw new InvalidOperationException("Took a player");
        }

        if (tick is > 12 and < 74 && delay == 0 && bound.Contains(first!))
        {
            delay = tick - 12;
            original = bound[first!];
        }

        if (tick == 74)
        {
            if (delay is < 1 or > 35 || original == null || !ReferenceEquals(original, bound[first!]))
            {
                throw new InvalidOperationException($"Automatic binding failed, latency {delay}, bound {bound.Count}");
            }

            Command("release LateArrival");
            second = Create(crew, "SecondArrival");
        }

        if (tick == 138)
        {
            if (bound.Contains(first!) || !bound.Contains(second!))
            {
                throw new InvalidOperationException("Release or second arrival failed");
            }

            Command("bind auto off");
            outside = Create(crew, "AfterOff");
        }

        if (tick == 204)
        {
            if (bound.Contains(first!) || bound.Contains(outside!) || !bound.Contains(second!))
            {
                throw new InvalidOperationException("Auto off failed");
            }

            Command("bind auto");
        }

        if (tick == 264)
        {
            if (!bound.Contains(first!) || !bound.Contains(second!) || !bound.Contains(outside!))
            {
                throw new InvalidOperationException("Auto restart failed");
            }

            second!.IsRemotePlayer = true;
        }

        if (tick == 317)
        {
            if (bound.Contains(second!))
            {
                throw new InvalidOperationException("Kept a player takeover");
            }

            Command("bind auto status");
            Console.WriteLine($"World binding passed, first arrival in {delay} ticks");
        }
    }
}
