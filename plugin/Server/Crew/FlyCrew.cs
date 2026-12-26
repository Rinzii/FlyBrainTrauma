using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Barotrauma;

namespace FlyBrainTrauma;

internal sealed partial class FlyCrew : IDisposable
{
    private readonly BrainBatch engine;
    private readonly BrainRoster roster;
    private readonly BrainLibrary library;
    private readonly Action<string> log;
    private readonly Dictionary<AICharacter, CrewBrain> brains = new();
    private readonly HashSet<Character> observed = new();
    private readonly CrewIndex index = new();
    private readonly JobTest jobTest = new();
    private readonly SceneTest sceneTest;
    private ulong nextCharacters;
    private ulong nextEquipment;
    private readonly CrewChat chat = new();
    private readonly HashSet<AICharacter> excluded = new();
    private CrewBrain? watched;
    private readonly Queue<(AICharacter Bot, bool World)> pending = new();
    private readonly HashSet<AICharacter> worldBots = new();
    private readonly HashSet<AICharacter> present = new();
    private uint round = 1;
    private float speed;
    private float scanIn;
    private bool muted;
    private object? session;
    private BindingMode? automaticRequested;

    public FlyCrew(string graphPath, Action<string> log, ComputeOptions settings, BrainRoster roster)
    {
        this.roster = roster;
        engine = BrainBatch.Load(graphPath, settings);
        string root = Environment.GetEnvironmentVariable("FBT_MEMORY_ROOT") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FlyBrainTrauma", "Brains");
        library = new BrainLibrary(root, log);
        configuration = LoadRegions(graphPath);
        ServerCost.Profile.Root = Path.Combine(root, "Profiles");
        Calibration = new LiveCalibration(engine, graphPath, root, settings);
        this.log = log;
        sceneTest = new SceneTest(log);
        log($"FlyBrainTrauma backend {engine.Device}");
    }

    public BindingMode Binding { get; private set; }
    public bool Automatic => Binding != BindingMode.Off;
    public IEnumerable<AICharacter> Bound => brains.Keys;
    public string Status(AICharacter bot) => brains[bot].Status;
    public string Memory(AICharacter bot) => brains[bot].History.Report();
    public bool Learning => engine.Learning;
    public bool Foresight { get => index.Foresight; set => index.Foresight = value; }
    public bool Leisure { get => index.Leisure; set => index.Leisure = value; }
    public DeviceReading Device => engine.Device;
    internal LiveCalibration Calibration { get; }
    public void Configure(ComputeOptions settings) => Calibration.Configure(settings);
    internal CrewBrain? Watched => watched;
    internal int BrainCount => brains.Count;
    internal Dictionary<AICharacter, CrewBrain>.ValueCollection Members => brains.Values;

    public string TestScene(string[] args) => sceneTest.Run(args, brains.Keys);

    public string DebugJobs(string action, List<AICharacter> selected)
    {
        if (CrewBrain.Views.Contains(action))
        {
            return string.Join("\n", selected.Select(bot => brains[bot].Report(action)));
        }

        if (action == "undo")
        {
            return jobTest.Undo();
        }

        if (action == "jobtest")
        {
            return jobTest.Start(selected, brains);
        }

        if (action == "rouse")
        {
            foreach (var bot in selected)
            {
                brains[bot].Rouse();
            }

            return $"Cleared stuck activity in {(selected.Count == 1 ? $"{selected[0].Name}'s brain" : $"{selected.Count} crew brains")}. What they learned is kept.";
        }

        if (action == "measure")
        {
            foreach (var bot in selected)
            {
                brains[bot].Measure();
            }

            return $"Started measuring {selected.Count} crew. Use fbt debug jobs.";
        }

        var report = jobTest.Report();
        string lines = string.Join("\n", selected.Select(bot => brains[bot].Jobs()));
        return report.Length == 0 ? lines : $"{report}\n{lines}";
    }

    public void SetLearning(bool enabled)
    {
        engine.Learning = enabled;
        if (GameMain.GameSession?.GameMode is { } mode)
        {
            roster.Learn(mode, enabled);
        }
    }

    public void Persist(AICharacter? bot, string operation)
    {
        var refused = new List<string>();
        foreach (var (target, brain) in brains)
        {
            if (bot != null && target != bot)
            {
                continue;
            }

            try
            {
                if (operation is "load" or "import")
                {
                    brain.History.Load(import: operation == "import");
                }
                else
                {
                    brain.History.Save(export: operation == "export");
                }
            }
            catch (Exception error)
            {
                refused.Add($"{target.Name}: {error.Message}");
            }
        }

        if (refused.Count != 0)
        {
            throw new InvalidOperationException(string.Join(", ", refused));
        }
    }

    public static void Record(BrainRoster roster, CampaignMode mode, XElement root, bool loading)
    {
        var infos = mode.CrewManager.GetCharacterInfos(includeReserveBench: true).Where(info => loading || GameLink.Saves(info)).ToArray();
        foreach (var info in infos)
        {
            if (!loading && info.Character is AICharacter bot)
            {
                FlyWallets.Settle(bot);
            }
        }

        var members = infos.Select(info => ((object)info, info.OriginalName ?? info.Name ?? "", info.IsOnReserveBench));
        roster.Campaign(mode, root, members, loading);
    }

    public void Campaign(CampaignMode mode, XElement root, bool loading)
    {
        try
        {
            Record(roster, mode, root, loading);
            if (loading)
            {
                session = null;
            }
            else
            {
                foreach (var brain in brains.Values)
                {
                    brain.History.Save(automatic: true, checkpoint: true);
                }

                library.SaveSuspended();
            }
        }
        catch (Exception error)
        {
            if (roster.Blocked(mode))
            {
                pending.Clear();
                transitions.Clear();
                log($"New fly brain bindings and roster saves disabled until a valid campaign is loaded ({error.Message})");
            }
            else
            {
                log($"Could not save the fly brain campaign ({error.Message})");
            }
        }
    }

    public float[]? Read() => CrewBrain.Read(watched, Regions);

    public static IEnumerable<AICharacter> Candidates()
    {
        if (GameMain.GameSession is not { IsRunning: true, RoundEnding: false })
        {
            return Array.Empty<AICharacter>();
        }

        return GameSession.GetSessionCrewCharacters(CharacterType.Bot).OfType<AICharacter>().Where(Eligible).OrderBy(bot => bot.ID);
    }

    private static bool Eligible(AICharacter bot)
        => !bot.Removed && !bot.IsDead && bot.IsHuman && bot.IsBot && bot.TeamID == CharacterTeamType.Team1 &&
           !GameLink.Disconnected(bot) && bot.Info is { IsOnReserveBench: false, PermanentlyDead: false };

    public void SetAutomatic(BindingMode? choice)
    {
        automaticRequested = choice;
        regionalOverride = null;
        Binding = choice ?? BindingMode.Off;
        if (GameMain.GameSession?.GameMode is { } mode)
        {
            roster.SetAutomatic(mode, choice);
            Binding = roster.Automatic(mode);
        }

        if (choice is BindingMode.Crew or BindingMode.World)
        {
            foreach (var bot in Candidates())
            {
                roster.Bind(bot.Info, true);
            }
        }

        pending.Clear();
        excluded.Clear();
        scanIn = 0f;
    }

    public void Watch(AICharacter bot) => watched = brains[bot];

    private static string ServerId => Environment.GetEnvironmentVariable("FBT_SERVER_ID") ??
        $"{Path.GetFullPath(AppContext.BaseDirectory)}|{GameMain.NetworkMember?.ServerSettings.Port}";

    public string Bind(AICharacter bot) => Bind(bot, null);

    private string Bind(AICharacter bot, Resident? resident)
    {
        if (brains.ContainsKey(bot))
        {
            return $"{bot.Name} already has a fly brain";
        }

        var brain = new CrewBrain(engine, chat, index, log);
        try
        {
            brain.Mute(muted);
            var mode = GameMain.GameSession.GameMode ?? throw new InvalidOperationException("Start a round before binding");
            var identity = resident?.Identity ?? roster.Identify(ServerId, mode, bot.Info);
#if FBT_PROFILE
            if (resident == null && Environment.GetEnvironmentVariable("FBT_BENCH_MODE") != null)
            {
                identity = new BrainIdentity(new Guid(1, 0, 0, new byte[8]), new Guid(2, 0, 0, new byte[8]),
                    new Guid(brains.Count + 1, 0, 0, new byte[8]));
            }
#endif
            if (brains.Values.Any(other => other.History.Identity == identity))
            {
                throw new InvalidOperationException("This identity is already bound");
            }

            if (resident == null && brains.Count == BrainBatch.MaxBrains)
            {
                MakeRoomForCrew();
            }

            bool expected = resident == null ? roster.Expected(bot.Info) : roster.Expected(identity);
            brain.Bind(bot, library, identity, expected, regional: resident != null);
            if (resident == null)
            {
                roster.Bind(bot.Info, true);
                FlyWallets.Enlist(bot);
            }
            else
            {
                if (resident.Durable)
                {
                    roster.Expect(identity);
                }

                activeResidents.Add(bot);
            }

            brains.Add(bot, brain);
            watched ??= brain;
            excluded.Remove(bot);
            return $"{bot.Name} now has a fly brain";
        }
        catch (Exception e)
        {
            brain.Dispose();
            excluded.Add(bot);
            return $"Could not bind {bot.Name}: {e.Message}";
        }
    }

    public void Mute(AICharacter? bot, bool value)
    {
        if (bot == null)
        {
            muted = value;
        }

        foreach ((AICharacter target, CrewBrain brain) in brains)
        {
            if (bot != null && target != bot)
            {
                continue;
            }

            try
            {
                brain.Mute(value);
            }
            catch (Exception e)
            {
                excluded.Add(target);
                Remove(target, $"the fly brain failed: {e.Message}");
            }
        }
    }

    public void Reset(AICharacter? bot)
    {
        if (bot != null)
        {
            brains[bot].Reset();
            return;
        }

        engine.ResetAll();
        foreach (CrewBrain brain in brains.Values)
        {
            brain.ClearHistory();
        }
    }

    public void Release(AICharacter? bot)
    {
        if (bot != null)
        {
            excluded.Add(bot);
            if (!activeResidents.Contains(bot))
            {
                roster.Bind(bot.Info, false);
            }

            Remove(bot, "released by command");
            return;
        }

        if (Automatic)
        {
            excluded.UnionWith(Candidates());
            excluded.UnionWith(worldBots);

            foreach (var (waiting, _) in pending)
            {
                excluded.Add(waiting);
            }

            pending.Clear();
        }

        foreach (var member in brains.Keys)
        {
            if (!activeResidents.Contains(member))
            {
                roster.Bind(member.Info, false);
            }
        }

        SetRegional(false);
        Clear("released by command");
    }

    private void Remove(AICharacter bot, string reason)
    {
        if (!brains.Remove(bot, out CrewBrain? brain))
        {
            return;
        }

        activeResidents.Remove(bot);
        worldBots.Remove(bot);
        FlyWallets.Settle(bot);

        if (watched == brain)
        {
            watched = brains.Values.FirstOrDefault();
        }

        try
        {
            using var owned = brain;
            brain.Release(reason);
        }
        catch (Exception e)
        {
            log($"Could not release {bot.Name}: {e.Message}");
        }
    }

    public void Update(float deltaTime)
    {
        ServerCost.BeginFrame();
        library.Poll();
        PollRegions(deltaTime);
        sceneTest.Update(deltaTime);
        if (GameMain.GameSession is { IsRunning: true, RoundEnding: false, GameMode: { } mode } && !ReferenceEquals(session, mode))
        {
            session = mode;
            if (automaticRequested is { } choice)
            {
                roster.SetAutomatic(mode, choice);
            }

            Binding = roster.Automatic(mode);
            engine.Learning = roster.Learning(mode);
#if FBT_PROFILE
            if (Environment.GetEnvironmentVariable("FBT_BENCH_MODE") == "off")
            {
                engine.Learning = false;
            }
#endif
            scanIn = 0f;
        }

        ServerCost.Begin(MeterField.Index);
        if (brains.Count > 0 && engine.UpdateIndex >= nextCharacters)
        {
            index.Update(observed, WitnessDeath);
            nextCharacters = engine.UpdateIndex + 6;
        }

        if (brains.Count > 0 && engine.UpdateIndex >= nextEquipment)
        {
            index.IndexEquipment();
            nextEquipment = engine.UpdateIndex + 15;
        }
        ServerCost.End(MeterField.Index);

        foreach ((AICharacter bot, CrewBrain brain) in brains)
        {
            try
            {
                if (activeResidents.Contains(bot))
                {
                    if (!RegionalEnabled || !NpcIdentity.Eligible(bot) || brain.History.Blocked)
                    {
                        Remove(bot, "regional control no longer available");
                        scanIn = 0f;
                        continue;
                    }
                }
                else if (worldBots.Contains(bot) ? !WorldBot.Available(bot) : !Eligible(bot))
                {
                    Remove(bot, "no longer a crew bot");
                    continue;
                }

                ServerCost.Begin(MeterField.Sense);
                brain.Sense(deltaTime);
                ServerCost.End(MeterField.Sense);

                if (brain.Bot == null)
                {
                    excluded.Add(bot);
                    Remove(bot, "the bot was released");
                }
            }
            catch (Exception e)
            {
                excluded.Add(bot);
                Remove(bot, $"the fly brain failed: {e.Message}");
            }
        }

        if (brains.Count > 0)
        {
            ServerCost.Begin(MeterField.Submit);
            engine.Submit(round);
            ServerCost.End(MeterField.Submit);

            ServerCost.Begin(MeterField.Poll);
            engine.Poll();
            ServerCost.End(MeterField.Poll);

            if (engine.UpdateIndex % 60 == 0)
            {
                speed = engine.Speed();
            }

            foreach ((AICharacter bot, CrewBrain brain) in brains)
            {
                try
                {
                    ServerCost.Begin(MeterField.Apply);
                    brain.Apply(round, speed);
                    ServerCost.End(MeterField.Apply);
                }
                catch (Exception e)
                {
                    excluded.Add(bot);
                    Remove(bot, $"the fly brain failed: {e.Message}");
                }
            }
        }

        scanIn -= deltaTime;
        if (scanIn <= 0f && session != null)
        {
            ScanCrew();
        }

        int admissions = regions.AdmissionsPerTick;
        while (brains.Count - activeResidents.Count < BrainBatch.MaxBrains && pending.TryDequeue(out var queued))
        {
            var (next, world) = queued;
            if (!brains.ContainsKey(next) && !excluded.Contains(next) &&
                (world ? Binding == BindingMode.World && WorldBot.Available(next) : Eligible(next)))
            {
                string message = Bind(next);
                --admissions;

                if (!brains.ContainsKey(next))
                {
                    log(message);
                }
                else if (world)
                {
                    worldBots.Add(next);
                }
                break;
            }
        }

        AdvanceRegions(admissions);
        ServerCost.EndFrame(engine, brains.Count, Regions);
    }

    private void ScanCrew()
    {
        observed.RemoveWhere(character =>
        {
            if (!character.Removed)
            {
                return false;
            }

            character.OnDeath -= WitnessDeath;
            return true;
        });

        scanIn = 0.5f;
        pending.Clear();
        excluded.RemoveWhere(static bot => bot.Removed);
        present.Clear();

        foreach (AICharacter bot in Candidates())
        {
            present.Add(bot);
            worldBots.Remove(bot);

            if (!roster.Blocked(session) && (Automatic && !roster.Released(bot.Info) || roster.Bound(bot.Info)) && !brains.ContainsKey(bot) && !excluded.Contains(bot))
            {
                pending.Enqueue((bot, false));
            }
        }

        if ((Binding == BindingMode.World || worldBots.Count != 0) && !roster.Blocked(session) &&
            GameMain.GameSession is { IsRunning: true, RoundEnding: false })
        {
            foreach (var character in Character.CharacterList)
            {
                if (character is not AICharacter bot || present.Contains(bot) || excluded.Contains(bot) ||
                    activeResidents.Contains(bot) || RegionalEnabled && bot.TeamID == CharacterTeamType.FriendlyNPC ||
                    Binding != BindingMode.World && !worldBots.Contains(bot) || !WorldBot.Available(bot))
                {
                    continue;
                }

                present.Add(bot);

                if (brains.ContainsKey(bot))
                {
                    worldBots.Add(bot);
                }
                else
                {
                    pending.Enqueue((bot, true));
                }
            }
        }

        foreach (AICharacter bot in brains.Keys)
        {
            if (!present.Contains(bot) && !activeResidents.Contains(bot))
            {
                Remove(bot, "left the crew");
            }
        }

        ScanRegions(present);
    }

    private void WitnessDeath(Character victim, CauseOfDeath cause)
    {
        if (cause.Type == CauseOfDeathType.Disconnected)
        {
            return;
        }

        foreach (CrewBrain brain in brains.Values)
        {
            try
            {
                brain.WitnessDeath(victim);
            }
            catch (Exception error)
            {
                log($"Fly speech unavailable: {error.Message}");
            }
        }
    }

    private void Clear(string reason)
    {
        foreach (Character character in observed)
        {
            character.OnDeath -= WitnessDeath;
        }

        observed.Clear();
        present.Clear();
        nextEquipment = nextCharacters = 0;
        foreach (AICharacter bot in brains.Keys)
        {
            Remove(bot, reason);
        }

        index.Clear();
    }

    public void EndRound()
    {
        jobTest.Clear();
        sceneTest.Clear();
#if FBT_PROFILE
        engine.EndRecording();
#endif
        ServerCost.Profile.Stop();
        Clear("the round ended");
        CloseRegions();
        session = null;
        ++round;
        excluded.Clear();
        pending.Clear();
        scanIn = 0f;
    }

    public void Dispose()
    {
        Binding = BindingMode.Off;
        Clear("the plugin was unloaded");
        CloseRegions();
        try
        {
            library.Dispose();
        }
        finally
        {
            Calibration.Dispose();
            engine.Dispose();
        }

        ServerCost.Profile.Finish();
    }
}
