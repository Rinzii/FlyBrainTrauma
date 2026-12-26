using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace FlyBrainTrauma;

internal sealed partial class CrewBrain : IDisposable
{
    private const float SightM         = 10f;
    private const int SightChecksEvery = 6;
    private const float RateSmoothing  = 0.1f;
    private const float Uneasy         = 0.3f;
    private const SpeechContext NearAndVisible = SpeechContext.Near | SpeechContext.Visible;

    private readonly BrainBatch engine;
    private readonly CrewChat chat;
    private readonly CrewIndex index;
    private readonly Action<string> log;
    private readonly List<Sighting> sightings = new();
    private readonly List<ushort> departed = new();
    private readonly Dictionary<ushort, GuardPass> guards = new();
    private CrewWork work;
    private Drives drives = new(0);
    private FlySpeech? speech;
    private CrewGoal? lastInteraction;
    private bool alarmed;
    private readonly Diary diary = new();
    private (int Feeling, string About)? dream;
    private float vitality;
    private ulong ache;
    private uint danger;
    private bool witnessed;
    private ushort? nearbyBody;
    private Item? lastElectricalFix;
    private uint? failedCue;
    private bool resetBefore;
    private bool threatened;
    public Experience LastInput { get; private set; }
    private static readonly Identifier Quip = "flybraintrauma.quip".ToIdentifier();

    private LoomingField field = new();
    private Walk walk          = new();
    private float walking;
    private Vector2 lastPosition;
    private Submarine? lastSubmarine;
    private AICharacter? bot;
    private AIController? original;
    private FlyCrewController? fly;
    private Command latest;
    private Stimulus? seen;
    private BrainBatch.Slot? brain;
    private BrainLibrary.Binding? history;
    public BrainLibrary.Binding History => history!;
    private Item? repairing;
    private int interactions;
    private int failures;
    private int finished;
    private int repairs;
    private int fixesStarted;
    private float progress;
    private float beforeRepair;
    private ulong measuring;
    private CrewTask? lastFailure;
    private ushort lastRepair;
    private bool available;
    private ulong seed;
    private uint epoch;
    private bool welding;
    private int updates;
    private float giantFiberHz;
    private uint sampleFrame;
    private SpikeWindow sample;
    private float speed;

    public CrewBrain(BrainBatch engine, CrewChat chat, CrewIndex index, Action<string> log)
    {
        this.engine = engine;
        this.chat = chat;
        this.index = index;
        this.log    = log;
        work = new CrewWork(index);
    }

    public bool Muted { get; private set; }
    public bool HasObjective => work.Goal is { Idle: false, Task: not CrewTask.Pastime } && available;
    public AICharacter? Bot => bot;
    internal BrainBatch.Slot? Slot => brain;
    internal uint Epoch => epoch;

    public string Status => bot is null
        ? "no crewmate is bound"
        : $"{bot.Name} #{seed}: {(Muted ? "muted" : "bound")}, {Job()}, sees {Seen()}, walk {Movement():0.00}, giant fiber {giantFiberHz:0} Hz, escape {MathF.Abs(walking):0.00}, raw thrust {latest.Thrust:0.00}, approach {latest.Approach:0.00}, MN9 {latest.ActHz:0} Hz, brain {speed:0.00}x game time, {BehindMs():0} ms behind, waited {engine.WaitMs:0.0} ms";

    public void Bind(AICharacter crewmate, BrainLibrary library, BrainIdentity identity, bool expected = false, bool regional = false)
    {
        Release("another crewmate was chosen");
        seed = identity.Seed;
        resetBefore = false;
        speech = new FlySpeech(seed, chat);
        brain = engine.StartBrain(seed);
        history = library.Attach(brain, identity, crewmate.Name, engine.UpdateIndex, expected);
        if (Muted)
        {
            brain.Mute(true);
        }

        InitializeSenses(crewmate);

        crewmate.DeselectCharacter();
        crewmate.SelectedItem = null;

        if (!crewmate.IsClimbing)
        {
            crewmate.ReleaseSecondaryItem();
        }

        original = crewmate.AIController;
        fly      = FlyCrewController.For(crewmate, () => walking, index, regional);
        bot      = crewmate;
        crewmate.SetAI(fly);
        CarryOrders(crewmate, fly);
        fly.Sync();
        log($"{crewmate.Name} now has a fly brain");
    }

    private static void CarryOrders(AICharacter crewmate, HumanAIController controller)
    {
        if (crewmate.CurrentOrders is not { } orders)
        {
            return;
        }

        controller.ObjectiveManager.CurrentOrders.Clear();
        foreach (Order order in orders.ToArray())
        {
            controller.SetOrder(order, speak: false);
        }
    }

    public void Reset()
    {
        brain!.Reset();
        ClearHistory();
    }

    public void Rouse()
    {
        brain!.Rouse();
        work.Rouse(fly!);
    }

    public void ClearHistory(bool reset = true)
    {
        if (reset)
        {
            History.ResetHistory();
        }

        CancelSpeech(bot!);
        InitializeSenses(bot!);
        fly!.ClearHistory();
        var moment = !reset ? Moment.Restore : resetBefore ? Moment.RepeatedReset : Moment.Reset;
        resetBefore |= reset;
        React(moment, evidence: moment);
    }

    private void InitializeSenses(AICharacter crewmate)
    {
        field = new LoomingField();
        work = new CrewWork(index, seed, CrewSenses.Station(crewmate));
        drives = new Drives(seed);
        diary.Clear();
        dream = null;
        index.Alarms.Remove(crewmate);
        Measure();
        walk = new Walk();
        speech!.ClearMoment();
        ClearHazards();
        ClearMedicine();
        ClearShip();
        ClearSecurity();
        lastElectricalFix = null;
        failedCue = null;
        ++epoch;
        welding = false;
        lastInteraction = null;
        alarmed = false;
        vitality = crewmate.Vitality;
        ache = 0;
        danger = 0;
        threatened = false;
        witnessed = false;
        nearbyBody = null;
        LastInput = default;
        walking = 0f;
        lastPosition = crewmate.Position;
        lastSubmarine = crewmate.Submarine;
        latest = default;
        seen = null;
        repairing = null;
        available = false;
        giantFiberHz = 0f;
        sampleFrame = 0;
        sample = default;
        speed = 0f;
        updates = 0;
        guards.Clear();
        sightings.Clear();
        departed.Clear();
    }

    public bool Release(string reason)
    {
        using var slot = brain;
        using var binding = history;
        history = null;
        brain = null;
        repairing = null;
        if (bot is not { } released)
        {
            return false;
        }

        bot  = null;
        seen = null;
        index.Alarms.Remove(released);
        try
        {
            CancelSpeech(released);
            work.Stop(fly!);
        }
        finally
        {
            if (!released.Removed && ReferenceEquals(released.AIController, fly))
            {
                released.AnimController.TargetMovement = Vector2.Zero;
                released.SetAI(original);

                if (original is HumanAIController human && !released.IsDead && !released.IsPlayer && released.CurrentOrders != null)
                {
                    CarryOrders(released, human);
                    FlyCrewController.Announce(released);
                }
            }

            index.Relieve(released);
        }

        original = null;
        fly      = null;
        log($"{released.Name} has its own mind back: {reason}");

        return true;
    }

    public void Mute(bool muted)
    {
        Muted = muted;
        if (bot is not null)
        {
            brain!.Mute(muted);
            latest = default;

            if (muted)
            {
                ClearHazards();
                ClearMedicine();
                CancelSpeech(bot);
                work.Stop(fly!);
                fly!.Sync();
                walking = 0f;
                repairing = null;
            }
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "aiChatMessageQueue")]
    private static extern ref List<AIChatMessage> Messages(Character character);

    private static void CancelSpeech(Character character) =>
        Messages(character).RemoveAll(static message => message.Identifier == Quip);

    public void WitnessDeath(Character victim)
    {
        if (bot is null || bot == victim || Muted || bot.Removed || bot.IsDead || victim.Removed ||
            !bot.Enabled || bot.IsUnconscious || bot.IsIncapacitated || bot.CharacterHealth.Stun > 0f ||
            ConvertUnits.ToSimUnits(victim.WorldPosition - bot.WorldPosition).LengthSquared() > SightM * SightM ||
            !HumanAIController.IsFriendly(bot, victim) ||
            !CrewScene.Visible(bot, victim))
        {
            return;
        }

        witnessed = true;
        React(Moment.FriendlyDeath, SpeechContext.Visible | SpeechContext.Friendly, victim);

        if (!victim.IsHuman || victim.TeamID != bot.TeamID)
        {
            return;
        }

        if (!Character.CharacterList.Exists(other => other != bot && other.TeamID == bot.TeamID &&
            other.IsHuman && !other.Removed && !other.IsDead))
        {
            React(Moment.LastAlive);
        }

        if (bot.IsMedic)
        {
            React(Moment.Mortality);
        }

        var medic = bot.IsCaptain ? NearbyCrewmate("medic") : null;
        React(Moment.Casualties, medic == null ? default : NearAndVisible, medic);
    }

    private static string Role(Character? person) => person switch
    {
        { IsMedic: true } => "medic",
        { IsSecurity: true } => "security",
        { IsEngineer: true } => "engineer",
        { IsMechanic: true } => "mechanic",
        { IsCaptain: true } => "captain",
        { IsAssistant: true } => "assistant",
        _ => ""
    };

    private Character? NearbyCrewmate(string role)
    {
        foreach (var peer in fly!.Scene.People)
        {
            if (peer != bot && peer.TeamID == bot!.TeamID && CrewScene.Aware(peer) && Role(peer) == role &&
                ConvertUnits.ToSimUnits(peer.WorldPosition - bot.WorldPosition).LengthSquared() <= 2.5f * 2.5f &&
                CrewScene.Visible(bot, peer))
            {
                return peer;
            }
        }

        return null;
    }

    private void React(Moment moment, SpeechContext context = default, Character? recipient = null, Moment evidence = Moment.Quiet)
    {
        AICharacter speaker = bot!;
        bool allowed = !Muted && CrewScene.Aware(speaker) && speaker.CanSpeak && !speaker.IsLowInOxygen && speaker.SpeechImpediment < 100f &&
            GameMain.NetworkMember?.ServerSettings.DisableBotConversations != true && Messages(speaker).Count == 0;

        if (danger != 0 || work.Goal?.Task is CrewTask.Safety or CrewTask.Retreat or CrewTask.DivingGear or CrewTask.Fire or CrewTask.Shutdown)
        {
            context |= SpeechContext.Urgent;
        }

        if (threatened || work.Goal?.Task == CrewTask.Combat)
        {
            context |= SpeechContext.Combat;
        }

        if (speech!.React(moment, engine.UpdateIndex, allowed, context, Role(speaker), Role(recipient), evidence) is { } line)
        {
            speaker.Speak(line, ChatMessageType.Default, identifier: Quip);
        }
    }

    private void ReactToInteraction(CrewGoal goal, float actHz)
    {
        switch (goal.Task)
        {
            case CrewTask.Socialize when goal.Target is Character peer && actHz >= 40f && !threatened && danger == 0 &&
                CrewAction.InReach(bot!, goal) && CrewScene.Visible(bot!, peer) && CrewScene.Aware(peer):
                if (peer.IsMedic || peer.IsSecurity)
                {
                    React(peer.IsMedic ? Moment.MeetMedic : Moment.MeetGuard, NearAndVisible, peer);
                }
                else if (bot!.IsAssistant && peer.IsCaptain)
                {
                    React(Moment.Visit, NearAndVisible, peer);
                }
                else if (peer is AICharacter { AIController: FlyCrewController })
                {
                    React(Moment.MeetFly, NearAndVisible | SpeechContext.Fly, peer);
                }

                break;
            case CrewTask.Check:
                React(bot!.IsMechanic ? Moment.InspectMachine : Moment.Inspection);
                break;
            case CrewTask.Inspect:
                React(Moment.Idle);
                break;
            case CrewTask.Repair when bot!.IsEngineer && goal.Target is Item item &&
                CrewSenses.Requires(item, "electrical") && !item.IsFullCondition && CrewScene.Visible(bot, item):
                if (item == lastElectricalFix)
                {
                    React(Moment.RepeatedFault, evidence: Moment.RepeatedFault);
                }
                else
                {
                    React(Moment.Fault);
                }

                break;
            case CrewTask.Shutdown:
                React(Moment.ReactorFault);
                break;
            case CrewTask.Rescue when goal.Target is Character patient && patient != bot && CrewScene.Visible(bot!, patient):
                ExaminePatient(patient);
                break;
            case CrewTask.Combat:
                React(Moment.Attack);
                break;
        }
    }

    private void ObserveBody(AICharacter speaker, Character body)
    {
        var context = NearAndVisible | SpeechContext.DeadNearby;
        if (body.Info?.IsMale == true)
        {
            context |= SpeechContext.Male;
        }

        if (speaker.IsMedic && body.Info?.IsMale == true)
        {
            React(Moment.PronounceDeath, context);
        }
        else if (speaker.IsSecurity)
        {
            React(Moment.InvestigateDeath, context, NearbyCrewmate("medic"));
        }
        else if (speaker.IsCaptain && NearbyCrewmate("security") is { } guard)
        {
            React(Moment.Investigation, context, guard);
        }

        React(Moment.Corpse, context);
    }

    private void ReactToExperience()
    {
        var signal = speech!.Feedback(LastInput, engine.Learning);
        if (signal == Moment.Reward)
        {
            if (bot!.IsAssistant)
            {
                React(Moment.Praise, evidence: signal);
            }

            var peer = lastInteraction?.Target as Character ?? lastInteraction?.Order?.OrderGiver;
            if (peer != null && peer != bot && CrewScene.Aware(peer) && peer.TeamID == bot.TeamID &&
                ConvertUnits.ToSimUnits(peer.WorldPosition - bot.WorldPosition).LengthSquared() <= 2.5f * 2.5f &&
                CrewScene.Visible(bot, peer))
            {
                React(Moment.Reward, NearAndVisible, peer, signal);
            }
        }
        else if (signal != Moment.Quiet)
        {
            React(signal, evidence: signal);
        }
    }

    private void ReactToRepair(Item item)
    {
        if (item.GetComponent<Door>() != null)
        {
            React(Moment.RepairDoor);
        }
        else if (item.GetComponent<Vent>() != null || item.HasTag("oxygengenerator".ToIdentifier()))
        {
            React(Moment.RepairVent);
        }
        else if (item.GetComponent<Reactor>() != null)
        {
            React(Moment.RepairReactor);
        }
        else if (CrewSenses.Requires(item, "electrical"))
        {
            if (item.GetComponent<ConnectionPanel>() != null && item.HasTag("junctionbox".ToIdentifier()))
            {
                React(Moment.Wiring);
            }

            React(Moment.ElectricalWork, SpeechContext.Electrical);
        }
        else if (CrewSenses.Requires(item, "mechanical"))
        {
            React(Moment.MechanicalWork);
        }
    }

    private void Feel(float deltaTime)
    {
        bool accompanied = false;
        foreach (Character peer in fly!.Scene.People)
        {
            if (peer == bot || peer.TeamID != bot!.TeamID || !peer.IsHuman || peer.IsDead)
            {
                continue;
            }

            accompanied = true;
            if (updates % SightChecksEvery == 0 && index.Alarms.TryGetValue(peer, out float alarm))
            {
                drives.Overhear(alarm);
            }
        }

        drives.Crave(fly.Scene.Leisure ? Crave.Level(bot!) : 0f);
        drives.Pass(deltaTime, HasObjective, accompanied, roving: available && work.Goal is { Task: CrewTask.Inspect or CrewTask.Check });
    }

    public void Sense(float deltaTime)
    {
        if (bot is null)
        {
            return;
        }

        if (WhyLost(bot) is { } reason)
        {
            Release(reason);

            return;
        }

        ServerCost.Begin(MeterField.History);
        bool loaded = History.Update(engine.UpdateIndex);
        ServerCost.End(MeterField.History);
        if (loaded)
        {
            ClearHistory(reset: false);
        }

        if (History.Loading || History.Blocked)
        {
            available = false;
            return;
        }

        var controller = fly!;
        controller.Scene.Listen();
        available = !Muted && CrewScene.Aware(bot);
        if (!available)
        {
            LastInput = default;
            seen = null;
            repairing = null;
            witnessed = false;
            field = new LoomingField();
            lastPosition = bot.Position;
            vitality = bot.Vitality;
            brain!.Observe(null, default);
            index.Alarms.Remove(bot);
            return;
        }

        controller.Settle();
        if (controller.Failed && work.Goal is { Idle: false } failed)
        {
            ++failures;
            lastFailure = failed.Task;
            uint cue = failed.Cue;
            if (cue == failedCue)
            {
                React(Moment.RepeatedFailure, evidence: Moment.RepeatedFailure);
            }
            else
            {
                React(Moment.Failure);
            }

            failedCue = cue;
        }

        uint reward = 0;
        bool fumbled = controller.Failed && work.Goal is not { Task: CrewTask.Pastime };
        uint punishment = fumbled ? 2u : 0;
        uint outcome = fumbled ? work.Goal?.Cue ?? 0 : 0;
        string about = fumbled && work.Goal is { } botched ? Pastimes.About(botched) : "";

        if (repairing is { Removed: false } working && CrewScene.Visible(bot, working))
        {
            progress += MathF.Max(0f, working.ConditionPercentage - beforeRepair);
        }

        if (repairing is { Removed: false, IsFullCondition: true } repaired && beforeRepair < 100f &&
            CrewScene.Visible(bot, repaired) && !repaired.Repairables.Exists(r => r.CurrentFixer != null && r.CurrentFixer != bot))
        {
            ++repairs;
            lastRepair = repaired.ID;
            reward = 3;
            outcome = new CrewGoal(CrewTask.Repair, repaired, 1f).Cue;
            about = repaired.Name;
            log($"{bot.Name} finished repairing {repaired.Name} (100%)");

            bool electrical = CrewSenses.Requires(repaired, "electrical");
            if (electrical)
            {
                lastElectricalFix = repaired;
            }

            var mechanic = electrical && bot.IsEngineer ? NearbyCrewmate("mechanic") : null;
            var context = electrical ? SpeechContext.Electrical : default;
            React(Moment.RepairFinished, mechanic == null ? context : context | NearAndVisible, mechanic);
        }

        if (controller.Failure is { } failure)
        {
            log($"{bot.Name} failed {Job()}: {failure}");
        }

        ServerCost.Begin(MeterField.Look);
        Look(bot);
        ServerCost.End(MeterField.Look);

        Feel(deltaTime);
        ObserveHazards();
        ObserveMedicine();

        if (updates % SightChecksEvery == 0)
        {
            ObserveSecurity();
            ObserveShip();
        }

        Vector2 moved = lastSubmarine == bot.Submarine ? ConvertUnits.ToSimUnits(bot.Position - lastPosition) : Vector2.Zero;
        lastPosition = bot.Position;
        lastSubmarine = bot.Submarine;
        seen = field.Update(CollectionsMarshal.AsSpan(sightings), deltaTime, moved.X, moved.Y);

        if (available && controller.Finished && work.Goal is { Task: CrewTask.Socialize, Target: Character peer } visit &&
            visit.Matches(lastInteraction) && CrewSenses.StillNeeded(bot, controller, visit) && CrewAction.InReach(bot, visit) &&
            ISpatialEntity.IsCharacterVisible(peer, bot, seeThroughWindows: false))
        {
            reward = 2;
            outcome = visit.Cue;
            about = peer.Name;
            React(Moment.Farewell, NearAndVisible, peer);
            Shop.Gossip(bot, peer);
            Celebrate(Ambition.Progress(bot, peer));
        }
        else if (available && controller.Finished && work.Goal is { Idle: false, Task: not (CrewTask.Repair or CrewTask.Pastime) } done && done.Matches(lastInteraction))
        {
            ++finished;
            reward = 2;
            outcome = done.Cue;
            about = Pastimes.About(done);

            if (done.Order != null)
            {
                React(Moment.OrderCompleted);
            }
        }

        if (work.Reflect(drives) is { } lesson && outcome == 0 && lesson.Reward + lesson.Punishment > 0)
        {
            (outcome, reward, punishment, about) = (lesson.Goal.Cue, lesson.Reward, lesson.Punishment, Pastimes.About(lesson.Goal));
        }

        uint rewarded = outcome;
        ServerCost.Begin(MeterField.Scan);
        CrewStimulus stimulus = available && walking == 0f ? work.Sense(bot, controller, drives, engine.UpdateIndex, engine.Learning) : default;
        ServerCost.End(MeterField.Scan);
        uint hazard = bot.IsLowInOxygen ? 1u : bot.PressureTimer > 0f ? 2u : bot.CurrentHull is { } room && CrewSenses.VisibleFire(bot, room) > 0 ? 3u :
            bot.CurrentHull?.WaterPercentage > 55f ? 4u : 0;
        bool threat = seen is { Contrast: > 0f, DistanceM: <= 5f };
        if (hazard != 0 && danger != hazard || threat && !threatened)
        {
            drives.Frighten(0.6f);
            punishment = Math.Max(punishment, 2u);
            outcome = threat ? 14u : 13u + (hazard << 4);
            about = Scare(threat, hazard);
        }

        bool harmed = bot.Vitality < vitality - 0.1f;
        if (witnessed || harmed)
        {
            drives.Frighten(0.9f);
        }

        if (CrewDrive.Hurts(harmed, engine.UpdateIndex, ref ache) || witnessed)
        {
            punishment = 3;
            outcome = witnessed ? 16u : threat ? 14u : hazard != 0 ? 13u + (hazard << 4) : outcome != 0 ? outcome : 15u;
            about = witnessed ? "a friend getting hurt" : threat || hazard != 0 ? Scare(threat, hazard) : outcome == 15u ? "getting hurt" : about;
        }

        if (outcome != rewarded)
        {
            reward = 0;
        }

        if (hazard == 4 && danger != hazard && bot.IsAssistant &&
            controller.Scene.People.Exists(peer => peer.TeamID == bot.TeamID && CrewScene.Hear(peer, bot, Medium.Voice) > 0))
        {
            React(Moment.Flood, SpeechContext.Audience);
        }

        index.Alarms[bot] = drives.Alarm;
        danger = hazard;
        threatened = threat;
        vitality = bot.Vitality;
        witnessed = false;
        diary.Note(outcome, reward, punishment, about);
        if (updates % SightChecksEvery == 0)
        {
            Celebrate(Ambition.Progress(bot));
        }

        if (outcome == 0 && Dream(deltaTime) is { } replay)
        {
            (outcome, reward, punishment) = (replay.Cue, replay.Feeling > 0 ? 1u : 0u, replay.Feeling < 0 ? 1u : 0u);
        }

        LastInput = outcome == 0 ? stimulus.Experience : new Experience(outcome, outcome, reward, punishment);
        stimulus = stimulus with { Experience = LastInput };
        brain!.Observe(seen, stimulus);
        ++updates;
    }

    private static string Scare(bool threat, uint hazard) => threat ? "something rushing at me" : hazard switch
    {
        1 => "running out of air",
        2 => "the pressure",
        3 => "a fire",
        _ => "the flood"
    };

    private (uint Cue, int Feeling, string About)? Dream(float deltaTime)
    {
        if (!fly!.Asleep)
        {
            if (dream is { } memory && danger == 0 && drives.Alarm < Uneasy)
            {
                Pastimes.Say(bot!, memory.Feeling > 0 ? $"I had a nice dream about {memory.About}." : $"I had a bad dream about {memory.About}.", "flybraindream");
            }

            dream = null;
            diary.Wake();
            return null;
        }

        var replay = diary.Sleep(deltaTime);
        if (dream == null && replay is { } first)
        {
            dream = (first.Feeling, first.About);
        }

        return replay;
    }

    private void Celebrate(Aspiration? met)
    {
        if (met is not { } aim)
        {
            return;
        }

        drives.Discover(1f);
        Pastimes.Say(bot!, $"I did it. I said I'd {Ambition.Describe(aim)}.", "flybrainaspirationmet");
    }

    public void Apply(uint round, float batchSpeed)
    {
        speed = batchSpeed;
        if (brain!.Latest is { } command && command.RoundEpoch == round)
        {
            float rate    = command.GiantFiberSpikes * 2000f / Math.Max(command.SliceSteps, 1u);
            giantFiberHz += (rate - giantFiberHz) * RateSmoothing;
            latest        = command;
            Paint.Steer(bot!, command.Approach);
            ServerCost.SpikeCount(command.SliceSpikes);
        }

        Command input = latest.BrainId == 0 || !available ? default : latest;
        Command drive = walk.StepCrew(fly!.OnBoard ? input with { Thrust = 0f } : input, engine.UpdateIndex, out walking);
        bool fleeing = FlySpeech.Alarm(drive, seen, engine.UpdateIndex);
        if (fleeing && !alarmed)
        {
            drives.Frighten(0.7f);
            React(Moment.Escape);
        }

        alarmed = fleeing;
        if (available)
        {
            ReactToExperience();
            var previousGoal = work.Goal;
            work.Apply(bot!, fly!, drive, engine.UpdateIndex);

            if (engine.Learning && previousGoal is { } old && work.Goal is { } selected && !selected.Matches(old))
            {
                React(Moment.ChangedChoice, evidence: Moment.ChangedChoice);
            }

            var previousFix = repairing;
            repairing = null;
            if (fly!.Acting && work.Goal is { Task: CrewTask.Repair, Target: Item { ConditionPercentage: < 100f } item })
            {
                foreach (var repair in item.Repairables)
                {
                    if (repair.CurrentFixer == bot && repair.CurrentFixerAction == Repairable.FixActions.Repair)
                    {
                        if (previousFix != item)
                        {
                            ++fixesStarted;
                            ReactToRepair(item);
                        }

                        repairing = item;
                        beforeRepair = item.ConditionPercentage;
                        break;
                    }
                }
            }

            if (fly.Acting && work.Goal is { } goal && !goal.Matches(lastInteraction))
            {
                ReactToInteraction(goal, drive.ActHz);

                if (!goal.Idle)
                {
                    ++interactions;
                }

                lastInteraction = goal;
            }
        }
        else if (Muted || !CrewScene.Dazed(bot!))
        {
            work.Stop(fly!);
        }

        fly!.Sync();
        bool activeTorch = available && fly!.Acting && work.Goal is { Task: CrewTask.Leak } leak &&
            bot!.IsMechanic && CrewAction.InReach(bot, leak) && Welding(bot);
        if (activeTorch && !welding)
        {
            React(Moment.Weld);
        }

        welding = activeTorch;
        if (work.Goal is not { } current || !current.Matches(lastInteraction))
        {
            lastInteraction = null;
        }
    }

    private static bool Welding(Character mechanic)
    {
        foreach (var tool in mechanic.HeldItems)
        {
            if (tool.HasTag("weldingequipment".ToIdentifier()) && tool.GetComponent<RepairTool>() is { IsActive: true })
            {
                return true;
            }
        }

        return false;
    }

    public static float[]? Read(CrewBrain? watched, RegionalCounts regions)
    {
        if (watched?.bot == null && regions.Total == 0)
        {
            return null;
        }

        var values = new float[(int)Readout.Count];
        ReadRegions(values, regions);
        watched?.Read(values);

        return values;
    }

    internal static void ReadRegions(Span<float> values, RegionalCounts regions)
    {
        values[(int)Readout.RegionalActive] = regions.Active;
        values[(int)Readout.RegionalSuspended] = regions.Suspended;
        values[(int)Readout.RegionalArchived] = regions.Archived;
        values[(int)Readout.RegionalLoading] = regions.Loading;
        values[(int)Readout.RegionalFailed] = regions.Failed;
        values[(int)Readout.RegionalTotal] = regions.Total;
    }

    internal unsafe void Read(Span<float> values, uint frame = 0)
    {
        if (bot is null)
        {
            return;
        }

        Command command = latest;

        values[(int)Readout.Bot]          = bot.ID;
        values[(int)Readout.Target]       = seen?.Id ?? 0;
        values[(int)Readout.Muted]        = Muted ? 1f : 0f;
        values[(int)Readout.DistanceM]    = seen?.DistanceM ?? 0f;
        values[(int)Readout.ClosingMps]   = seen?.ClosingMps ?? 0f;
        values[(int)Readout.Lc4LeftHz]    = command.Lc4Hz[0];
        values[(int)Readout.Lc4RightHz]   = command.Lc4Hz[1];
        values[(int)Readout.Lplc2LeftHz]  = command.Lplc2Hz[0];
        values[(int)Readout.Lplc2RightHz] = command.Lplc2Hz[1];
        values[(int)Readout.GiantFiberHz] = giantFiberHz;
        values[(int)Readout.Thrust]       = command.Thrust;
        values[(int)Readout.Turn]         = command.Turn;
        values[(int)Readout.Walk]         = Movement();
        values[(int)Readout.Speed]        = speed;
        values[(int)Readout.BehindMs]     = BehindMs();
        values[(int)Readout.Goal] = work.Goal?.Target switch
        {
            Gap { ConnectedWall: { } wall } => wall.ID,
            Entity entity => entity.ID,
            _ => 0
        };
        values[(int)Readout.Task] = work.Goal is { } chosen ? (int)chosen.Task + 1 : 0;
        values[(int)Readout.Phase] = (int)Phase;
        values[(int)Readout.Approach] = command.Approach;
        values[(int)Readout.ActHz] = command.ActHz;
        values[(int)Readout.Acting] = fly?.Acting == true ? 1f : 0f;

        MemoryReading memory = brain!.Memory;
        values[(int)Readout.Escape] = MathF.Abs(walking);
        values[(int)Readout.Epoch] = epoch;
        values[(int)Readout.BrainSeconds] = memory.Step / 2000f;
        values[(int)Readout.Pairings] = memory.Pairings;
        values[(int)Readout.ModifiedWeights] = memory.Modified;
        values[(int)Readout.Labile] = memory.Labile;
        values[(int)Readout.Stable] = memory.Stable;

        DeviceReading device = engine.Device;
        values[(int)Readout.WaitMs] = (float)engine.WaitMs;
        values[(int)Readout.Backend] = device.Backend;
        values[(int)Readout.GpuBusy] = device.Busy;
        values[(int)Readout.KernelMs] = device.KernelMs;
        values[(int)Readout.SyncMs] = device.SyncMs;
        values[(int)Readout.DeviceMiB] = device.AllocatedBytes / 1048576f;
        if (values.Length != CrewStream.Width)
        {
            return;
        }

        if (sampleFrame != frame)
        {
            sample = brain.Sample();
            sampleFrame = frame;
        }

        values[(int)Readout.Lc4LeftHz] = sample.Lc4Left;
        values[(int)Readout.Lc4RightHz] = sample.Lc4Right;
        values[(int)Readout.Lplc2LeftHz] = sample.Lplc2Left;
        values[(int)Readout.Lplc2RightHz] = sample.Lplc2Right;
        values[(int)Readout.GiantFiberHz] = sample.Steps == 0 ? 0 : sample.Giant * 2000f / sample.Steps;
        values[(int)Signal.Steps] = sample.Steps;
        values[(int)Signal.Slices] = sample.Slices;
        values[(int)Signal.Spikes] = sample.Spikes;
        values[(int)Signal.GiantSpikes] = sample.Giant;
        values[(int)Signal.LeftTurns] = sample.LeftTurns;
        values[(int)Signal.RightTurns] = sample.RightTurns;
        values[(int)Signal.PeakThrust] = sample.PeakThrust;
        values[(int)Signal.SliceMs] = sample.Slices == 0 ? 0 : sample.WallMs / sample.Slices;
        ulong step = sample.Steps > 0 ? sample.End : command.NeuralStep;
        values[(int)Readout.BrainSeconds] = step / 2000f;
        values[(int)Signal.StepLow] = step % CrewStream.StepRadix;
        values[(int)Signal.StepHigh] = step / CrewStream.StepRadix;

        values[(int)Signal.People] = available ? fly!.Scene.People.Count : 0;
        values[(int)Signal.Threats] = available ? sightings.Count : 0;
        values[(int)Signal.LeftCue] = sample.LeftCue;
        values[(int)Signal.RightCue] = sample.RightCue;
        values[(int)Signal.Contact] = sample.Contact ? 1 : 0;
        values[(int)Signal.Reward] = sample.Reward;
        values[(int)Signal.Punishment] = sample.Punishment;
        values[(int)Signal.Learning] = engine.Learning ? 1 : 0;

        uint flags = command.Flags | (sample.Flags & CrewStream.Discharge);
        values[(int)Signal.RequestedAndRecovery] = CrewStream.PackRecovery(device.Requested, flags, brain.Discharges);
        values[(int)Signal.Workers] = device.Threads;
        values[(int)Signal.Fallback] = device.Fallback;
        values[(int)Signal.Queued] = device.Queued;
        values[(int)Signal.WorkerMs] = device.WorkerMs;
    }

    public void Dispose() => Release("the plugin was unloaded");

    private float BehindMs() => latest.BrainId == 0 ? 0f : (engine.UpdateIndex - latest.UpdateIndex) * 1000f / 60f;

    private float Movement() => fly?.Navigating == true || fly?.Acting == true ? Math.Clamp(bot!.AnimController.TargetMovement.X, -1f, 1f) : walking;

    private CrewPhase Phase => History.Blocked ? CrewPhase.Blocked : History.Loading ? CrewPhase.Loading :
        Muted ? CrewPhase.Muted : !available ? CrewPhase.Unavailable : walking != 0f ? CrewPhase.Escaping :
        fly!.Failed ? CrewPhase.Failed : fly.Finished ? CrewPhase.Finished : fly.Navigating ? CrewPhase.Navigating :
        fly.Acting ? CrewPhase.Working : work.Goal.HasValue ? CrewPhase.InReach : CrewPhase.Looking;

    public void Measure()
    {
        measuring = engine.UpdateIndex;
        interactions = failures = repairs = fixesStarted = finished = 0;
        progress = 0f;
        lastFailure = null;
        lastRepair = 0;
    }

    public string Jobs()
    {
        static string Offer(CrewGoal? offer) => offer is { } candidate ? $"{candidate.Task} #{(candidate.Target as Entity)?.ID}" : "none";
        var item = work.Goal?.Target as Item;
        string state = repairing != null ? "repairing" :
            work.Goal?.Task == CrewTask.Repair && item != null && !CrewScene.Visible(bot!, item) ? "remembered" :
            work.Goal?.Task == CrewTask.Repair && item != null && item.Repairables.Exists(r => !r.HasRequiredItems(bot, false)) ? "needs tool" :
            Phase == CrewPhase.InReach ? "waiting for motor response" : Phase.ToString();
        string last = lastRepair == 0 ? "" : $", last #{lastRepair}";
        string error = lastFailure == null ? "" : $" (last {lastFailure})";
        return $"{bot!.Name} [{bot.Info.Job?.Prefab.Identifier}] {Job()} | {state}, MN9 {latest.ActHz:0.0} Hz, " +
            $"brain {CrewStream.Recovery(latest.Flags, brain!.Discharges)}, " +
            $"left {Offer(work.Left)}, right {Offer(work.Right)} of {work.Considering}, {work.Outlook}, alarm {drives.Alarm:0.00} | " +
            $"{(engine.UpdateIndex - measuring) / 60f:0.0}s, " +
            $"interactions {interactions}, fixer starts {fixesStarted}, repaired +{progress:0.0} points, repairs complete {repairs}{last}, " +
            $"other completions {finished}, failed {failures}{error}";
    }

    private string Job()
    {
        if (work.Goal is not { } goal)
        {
            return walking != 0f ? "escaping" : "looking for work";
        }

        string target = goal.Target switch
        {
            Item item when bot != null && CrewScene.Visible(bot, item) => $"{item.Name} #{item.ID} {item.ConditionPercentage:0.0}%",
            Item item => $"{item.Name} #{item.ID} (last seen)",
            Character character => character.Name,
            Hull room => string.IsNullOrWhiteSpace(room.DisplayName.Value) ? $"room #{room.ID}" : $"{room.DisplayName.Value} #{room.ID}",
            Gap gap => Breach(gap),
            Entity entity => $"#{entity.ID}",
            _ => "position"
        };

        string task = goal.Task == CrewTask.Shutdown ? "Emergency shutdown" : goal.Task.ToString();
        return $"{task} {target} ({fly?.Activity ?? Phase.ToString()})";
    }

    private string Seen() => seen is { } stimulus
        ? $"{(Entity.FindEntityByID((ushort)stimulus.Id) as Character)?.Name} at {stimulus.DistanceM:0.0} m closing {stimulus.ClosingMps:0.0} m/s"
        : "nobody";

    private string? WhyLost(AICharacter crewmate)
    {
        if (crewmate.Removed || crewmate.IsDead)
        {
            return "the body is gone";
        }

        if (crewmate.IsPlayer)
        {
            return "a player took over";
        }

        return ReferenceEquals(crewmate.AIController, fly) ? null : "something else replaced its controller";
    }

    private void PassGuard(AICharacter crewmate, Character guard)
    {
        Vector2 offset = ConvertUnits.ToSimUnits(guard.WorldPosition - crewmate.WorldPosition);
        if (guard.Removed || !guard.Enabled || guard.IsDead || guard.IsUnconscious ||
            offset.LengthSquared() > 2.5f * 2.5f || !HumanAIController.IsFriendly(crewmate, guard))
        {
            guards.Remove(guard.ID);
            return;
        }

        Vector2 position = ConvertUnits.ToSimUnits(crewmate.Position);
        ref GuardPass pass = ref CollectionsMarshal.GetValueRefOrAddDefault(guards, guard.ID, out _);
        if (pass.Cross(position.X, position.Y, offset.X, offset.Y) &&
            ISpatialEntity.IsCharacterVisible(guard, crewmate, seeThroughWindows: false))
        {
            React(Moment.PassGuard, NearAndVisible, guard);
        }
    }

    private void Look(AICharacter crewmate)
    {
        bool checksSight = updates % SightChecksEvery == 0;
        var scene = fly!.Scene;
        if (checksSight)
        {
            scene.RefreshPeople();
            departed.Clear();
            foreach (var id in guards.Keys)
            {
                bool present = false;
                foreach (var other in scene.People)
                {
                    if (other.ID == id)
                    {
                        present = true;
                        break;
                    }
                }
                if (!present)
                {
                    departed.Add(id);
                }
            }
            foreach (ushort id in departed)
            {
                guards.Remove(id);
            }
        }

        Character? body = null;
        sightings.Clear();
        foreach (Character other in scene.People)
        {
            if (checksSight && other.IsSecurity)
            {
                PassGuard(crewmate, other);
            }

            if (checksSight && body == null && other.IsHuman && other.IsDead &&
                ConvertUnits.ToSimUnits(other.WorldPosition - crewmate.WorldPosition).LengthSquared() <= 2.5f * 2.5f)
            {
                body = other;
            }

            if (!CrewSenses.CanThreaten(crewmate, other) || HumanAIController.IsFriendly(crewmate, other) ||
                !checksSight && !CrewScene.Visible(crewmate, other))
            {
                continue;
            }

            Vector2 offset = ConvertUnits.ToSimUnits(other.WorldPosition - crewmate.WorldPosition);
            sightings.Add(new Sighting(other.ID, offset.X, offset.Y, other.AnimController.Collider.GetMaxExtent(), true));
        }

        if (checksSight && nearbyBody != body?.ID)
        {
            nearbyBody = body?.ID;
            if (body != null)
            {
                ObserveBody(crewmate, body);
            }
        }
    }
}
