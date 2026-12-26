using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Barotrauma;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace FlyBrainTrauma;

internal sealed partial class FlyCrew
{
    private sealed class Resident(AICharacter bot, BrainIdentity identity, bool durable)
    {
        public readonly AICharacter Bot = bot;
        public readonly BrainIdentity Identity = identity;
        public readonly bool Durable = durable;
        public RegionalWindow Window;
        public BrainState Desired;
    }

    private readonly record struct Candidate(AICharacter Bot, RegionalWindow Window, bool Traveling, bool Bound, float Distance);

    private Task<RegionalSettings>? configuration;
    private RegionalSettings regions = new();
    private bool? regionalOverride;
    private bool configurationFailed;
    private double regionTime;
    private readonly HashSet<AICharacter> activeResidents = new();
    private readonly Dictionary<AICharacter, Resident> residents = new();
    private readonly HashSet<Resident> staged = new();
    private readonly Queue<Resident> transitions = new();
    private readonly List<Candidate> candidates = new();
    private readonly List<Vector2> anchors = new();
    private int capacity;

    public RegionalCounts Regions => library.Counts;
    public bool RegionalEnabled => !configurationFailed && configuration == null && (regionalOverride ?? (Automatic && regions.Enabled));
    public string RegionalStatus
    {
        get
        {
            var counts = Regions;
            string state = configurationFailed ? "invalid configuration" : configuration != null ? "configuring" : RegionalEnabled ? "on" : "off";
            return $"Regional NPCs {state}, {activeResidents.Count}/{capacity} active, {regions.RadiusMeters} m radius, " +
                $"all brains {counts.Active} active, {counts.Suspended} suspended, {counts.Archived} archived, " +
                $"{counts.Loading} pending, {counts.Failed} failed, {counts.Total} total";
        }
    }

    public void SetRegional(bool enabled)
    {
        regionalOverride = enabled;
        transitions.Clear();
        scanIn = 0f;
    }

    private static Task<RegionalSettings> LoadRegions(string graphPath) => Task.Run(() =>
    {
        string? path = Environment.GetEnvironmentVariable("FBT_REGIONAL_CONFIG");
        string file = path ?? Path.Combine(Path.GetDirectoryName(graphPath)!, "regions.json");
        var settings = path == null && !File.Exists(file) ? new RegionalSettings() : RegionalSettings.Parse(File.ReadAllText(file));

        return Environment.GetEnvironmentVariable("FBT_REGIONAL") switch
        {
            "1" => settings with { Enabled = true },
            "0" => settings with { Enabled = false },
            null => settings,
            _ => throw new InvalidDataException("FBT_REGIONAL must be 0 or 1")
        };
    });

    private void PollRegions(float deltaTime)
    {
        regionTime += deltaTime;
        if (configuration is not { IsCompleted: true } ready)
        {
            return;
        }

        configuration = null;
        try
        {
            regions = ready.GetAwaiter().GetResult();
            scanIn = 0f;
        }
        catch (Exception error)
        {
            configurationFailed = true;
            log($"Regional NPCs disabled ({error.Message})");
        }
    }

    private void ScanRegions(HashSet<AICharacter> crew)
    {
        transitions.Clear();
        candidates.Clear();
        if (roster.Blocked(session))
        {
            return;
        }

        foreach (var resident in staged)
        {
            resident.Desired = BrainState.Archived;
        }

        capacity = RegionalEnabled ? regions.Capacity(brains.Count - activeResidents.Count + pending.Count, engine.Device) : 0;
        if (capacity > 0 && GameMain.GameSession is { IsRunning: true, RoundEnding: false })
        {
            FindResidents(crew);
            SelectResidents();
        }

        foreach (var resident in staged)
        {
            bool active = activeResidents.Contains(resident.Bot);
            if (resident.Desired == BrainState.Archived || active && resident.Desired == BrainState.Suspended)
            {
                transitions.Enqueue(resident);
            }
        }

        foreach (var candidate in candidates)
        {
            if (!candidate.Bound && residents.TryGetValue(candidate.Bot, out var resident) &&
                resident.Desired is BrainState.Active or BrainState.Suspended)
            {
                transitions.Enqueue(resident);
            }
        }
    }

    private void FindResidents(HashSet<AICharacter> crew)
    {
        anchors.Clear();
        var main = Submarine.MainSub;
        if (main is { Removed: false })
        {
            anchors.Add(main.WorldPosition);
        }

        foreach (var character in Character.CharacterList)
        {
            if (character.Enabled && !character.IsDead && character.IsPlayer && character.TeamID == CharacterTeamType.Team1)
            {
                anchors.Add(character.WorldPosition);
            }
        }

        foreach (var character in Character.CharacterList)
        {
            if (character is not AICharacter bot || crew.Contains(bot) || excluded.Contains(bot))
            {
                continue;
            }

            try
            {
                if (!NpcIdentity.Eligible(bot))
                {
                    continue;
                }

                string category = NpcIdentity.Category(bot);
                if (!regions.Includes(category))
                {
                    continue;
                }

                float distance = float.PositiveInfinity;
                foreach (var anchor in anchors)
                {
                    distance = Math.Min(distance, Vector2.DistanceSquared(bot.WorldPosition, anchor));
                }

                distance = ConvertUnits.ToSimUnits(CcMath.Sqrt(distance));
                bool traveling = category == "traveler";
                var home = NpcIdentity.Home(bot);
                bool docked = main != null && home != null && (home == main || main.IsConnectedTo(home));
                bool bound = activeResidents.Contains(bot);
                var window = residents.TryGetValue(bot, out var known) ? known.Window : default;
                bool engaged = bound && brains[bot].HasObjective;
                window.Update(regions, regionTime, distance, traveling || docked || engaged, bound);
                if (window.Active || window.Warm)
                {
                    candidates.Add(new(bot, window, traveling, bound, distance));
                }
            }
            catch (Exception error)
            {
                excluded.Add(bot);
                log($"Cannot assess NPC {bot.ID} ({error.Message})");
            }
        }

        candidates.Sort(static (a, b) =>
        {
            int order = b.Window.Active.CompareTo(a.Window.Active);
            if (order == 0) order = b.Traveling.CompareTo(a.Traveling);
            if (order == 0) order = b.Bound.CompareTo(a.Bound);
            if (order == 0) order = a.Distance.CompareTo(b.Distance);
            return order == 0 ? a.Bot.ID.CompareTo(b.Bot.ID) : order;
        });
    }

    private void SelectResidents()
    {
        int selected = 0;
        int suspended = 0;
        foreach (var candidate in candidates)
        {
            bool activate = candidate.Window.Active && selected < capacity;
            if (!activate && suspended >= regions.SuspensionCapacity(selected))
            {
                break;
            }

            var bot = candidate.Bot;
            if (!residents.TryGetValue(bot, out var resident))
            {
                try
                {
                    string? key = NpcIdentity.StableKey(bot);
                    var id = key == null ? roster.Identify(ServerId, session!, bot) : roster.Regional(ServerId, session!, key);
                    resident = new Resident(bot, id, key != null);
                    residents.Add(bot, resident);
                    bot.OnDeath += ResidentDeath;
                }
                catch (Exception error)
                {
                    excluded.Add(bot);
                    log($"Cannot identify NPC {bot.ID} ({error.Message})");
                    continue;
                }
            }

            if (library.State(resident.Identity) is BrainState.Failed or BrainState.Removed)
            {
                continue;
            }

            resident.Window = candidate.Window;
            resident.Desired = activate ? BrainState.Active : BrainState.Suspended;
            staged.Add(resident);
            if (activate)
            {
                ++selected;
            }
            else
            {
                ++suspended;
            }
        }
    }

    private void AdvanceRegions(int budget)
    {
        int remaining = Math.Min(transitions.Count, regions.MaxPending + budget);
        while (budget > 0 && remaining-- > 0 && transitions.TryDequeue(out var resident))
        {
            var bot = resident.Bot;
            var id = resident.Identity;
            try
            {
                if (!staged.Contains(resident))
                {
                    continue;
                }

                if (library.Loading >= regions.MaxPending)
                {
                    transitions.Enqueue(resident);
                    break;
                }

                if (resident.Desired == BrainState.Archived)
                {
                    if (activeResidents.Contains(bot))
                    {
                        Remove(bot, "outside the active region");
                    }

                    if (NpcIdentity.PermanentlyRemoved(bot))
                    {
                        Retire(resident);
                    }
                    else
                    {
                        library.Archive(id);
                    }

                    staged.Remove(resident);
                    --budget;
                    continue;
                }

                if (!RegionalEnabled || excluded.Contains(bot) || !NpcIdentity.Eligible(bot))
                {
                    scanIn = 0f;
                    continue;
                }

                if (activeResidents.Contains(bot))
                {
                    brains[bot].History.Suspend();
                    Remove(bot, "regional brain suspended");
                    --budget;
                    continue;
                }

                if (library.Pending(id))
                {
                    transitions.Enqueue(resident);
                    continue;
                }

                var state = library.State(id);
                if (state is BrainState.Unknown or BrainState.Archived)
                {
                    if (!regions.CanStage(activeResidents.Count, library.Count(BrainState.Suspended)))
                    {
                        transitions.Enqueue(resident);
                        continue;
                    }

                    library.Prefetch(id, roster.Expected(id));
                    if (resident.Desired == BrainState.Active)
                    {
                        transitions.Enqueue(resident);
                    }
                    --budget;
                }
                else if (state == BrainState.Suspended && resident.Desired == BrainState.Active &&
                    activeResidents.Count < capacity && brains.Count < BrainBatch.MaxBrains)
                {
                    string message = Bind(bot, resident);
                    if (!brains.ContainsKey(bot))
                    {
                        log(message);
                    }
                    --budget;
                }
            }
            catch (Exception error)
            {
                excluded.Add(bot);
                if (activeResidents.Contains(bot))
                {
                    Remove(bot, "regional transition failed");
                }
                log($"NPC {bot.ID} regional transition failed ({error.Message})");
                --budget;
            }
        }
    }

    private void MakeRoomForCrew()
    {
        foreach (var bot in activeResidents)
        {
            Remove(bot, "slot needed by player crew");
            scanIn = 0f;
            break;
        }
    }

    private void ResidentDeath(Character victim, CauseOfDeath cause)
    {
        if (cause.Type != CauseOfDeathType.Disconnected && victim is AICharacter bot && residents.TryGetValue(bot, out var resident))
        {
            Retire(resident);
        }
    }

    private void Retire(Resident resident)
    {
        resident.Bot.OnDeath -= ResidentDeath;
        if (activeResidents.Contains(resident.Bot))
        {
            Remove(resident.Bot, "regional character permanently removed");
        }

        roster.Forget(resident.Identity);
        library.Remove(resident.Identity);
        residents.Remove(resident.Bot);
        staged.Remove(resident);
    }

    private void CloseRegions()
    {
        foreach (var resident in residents.Values)
        {
            if (!resident.Durable || NpcIdentity.PermanentlyRemoved(resident.Bot))
            {
                Retire(resident);
            }
            else
            {
                resident.Bot.OnDeath -= ResidentDeath;
                library.Archive(resident.Identity);
            }
        }

        residents.Clear();
        staged.Clear();
        transitions.Clear();
        candidates.Clear();
        anchors.Clear();
        regionTime = 0;
        capacity = 0;
    }
}
