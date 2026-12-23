using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class FlySpeechTests
{
    private const SpeechContext Nearby = SpeechContext.Near | SpeechContext.Visible;
    private const SpeechContext Witness = SpeechContext.Friendly | SpeechContext.Visible;
    private static readonly Dictionary<string, string> Lines = ReadLines();

    private static Dictionary<string, string> ReadLines()
    {
        using var stream = typeof(CrewChat).Assembly.GetManifestResourceStream("FlyBrainTrauma.lines.tsv")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1)
            .Select(row => row.TrimEnd('\r').Split('\t')).ToDictionary(fields => fields[0], fields => fields[^1]);
    }

    [Fact]
    public void EveryDialogueLineIsSelectable()
    {
        var heard = new HashSet<string>();
        var events = new HashSet<Moment>();
        void Listen(Moment moment, string role = "", string recipient = "", SpeechContext context = default,
            Moment evidence = Moment.Quiet)
        {
            for (ulong seed = 1; seed <= 512; ++seed)
            {
                var voice = new FlySpeech(seed, new CrewChat());
                if (voice.React(moment, 1, true, context, role, recipient, evidence) is { } line)
                {
                    heard.Add(line);
                    events.Add(moment);
                }
            }

            Assert.Contains(moment, events);
        }

        foreach (var moment in new[] { Moment.Escape, Moment.Failure, Moment.Idle, Moment.OrderCompleted,
            Moment.Restrained, Moment.Released, Moment.Attack, Moment.NearDeath, Moment.Oxygen, Moment.Explosion,
            Moment.LastAlive, Moment.Casualties })
        {
            Listen(moment, "mechanic");
        }

        Listen(Moment.Inspection, "engineer");
        Listen(Moment.Farewell, "engineer", "medic", Nearby);
        Listen(Moment.MeetMedic, "engineer", "medic", Nearby);
        Listen(Moment.MeetFly, "captain", "mechanic", Nearby | SpeechContext.Fly);
        Listen(Moment.FriendlyDeath, "engineer", "captain", Witness);
        Listen(Moment.EncounterHostile, "captain", context: Nearby | SpeechContext.Male);
        Listen(Moment.Corpse, "assistant", context: Nearby | SpeechContext.DeadNearby | SpeechContext.Male);

        foreach (var moment in new[] { Moment.TakeCommand, Moment.Disobedience, Moment.ApproachOutpost,
            Moment.Negotiating, Moment.NavigationLost, Moment.Evacuation })
        {
            Listen(moment, "captain");
        }

        Listen(Moment.PowerLoss, "captain", "engineer", Nearby);
        Listen(Moment.Investigation, "captain", "security", Nearby | SpeechContext.DeadNearby);
        Listen(Moment.Casualties, "captain", "medic", Nearby);
        Listen(Moment.Mortality, "medic");
        Listen(Moment.PronounceDeath, "medic", context: Nearby | SpeechContext.DeadNearby | SpeechContext.Male);
        Listen(Moment.ElectricalInjury, "medic", "engineer", Nearby);

        foreach (var moment in new[] { Moment.Medicine, Moment.Morphine, Moment.Antibiotics, Moment.TreatBurn,
            Moment.Psychosis, Moment.Prognosis, Moment.Checkup, Moment.Examine })
        {
            Listen(moment, "medic", "security", Nearby);
        }

        foreach (var moment in new[] { Moment.MeetGuard, Moment.PassGuard, Moment.Questioned, Moment.Arrested, Moment.Search })
        {
            Listen(moment, "mechanic", "security", Nearby);
        }

        Listen(Moment.Testimony, "security", "captain", Nearby);
        Listen(Moment.GatherTestimony, "security", "mechanic", Nearby);
        Listen(Moment.ArrestThief, "security", "assistant", Nearby);
        Listen(Moment.Restrain, "security", "assistant", Nearby);
        foreach (var moment in new[] { Moment.Investigating, Moment.Warning, Moment.WitnessCrime, Moment.WitnessTheft })
        {
            Listen(moment, "security", "assistant", SpeechContext.Visible);
        }

        Listen(Moment.InvestigateDeath, "security", "medic", Nearby | SpeechContext.DeadNearby);
        Listen(Moment.Shock, "engineer");
        Listen(Moment.ElectricalWork, "engineer", context: SpeechContext.Electrical);
        Listen(Moment.RepairFinished, "engineer", "mechanic", Nearby | SpeechContext.Electrical);
        Listen(Moment.ReactorFault, "engineer");
        Listen(Moment.Fault, "engineer");
        Listen(Moment.RepairReactor, "engineer");
        Listen(Moment.RepeatedFault, "engineer", evidence: Moment.RepeatedFault);
        Listen(Moment.Wiring, "engineer");

        foreach (var moment in new[] { Moment.MechanicalWork, Moment.InspectMachine, Moment.Weld,
            Moment.RepairFinished, Moment.RepairVent, Moment.RepairDoor })
        {
            Listen(moment, "mechanic");
        }

        foreach (var moment in new[] { Moment.Employment, Moment.Pay, Moment.Cleaning, Moment.Food,
            Moment.ConflictingOrders, Moment.Cargo })
        {
            Listen(moment, "assistant");
        }

        Listen(Moment.Flood, "assistant", context: SpeechContext.Audience);
        Listen(Moment.Visit, "assistant", "captain", Nearby);
        Listen(Moment.Praise, "assistant", evidence: Moment.Reward);
        Listen(Moment.Reward, "engineer", "assistant", Nearby, Moment.Reward);

        foreach (var moment in new[] { Moment.Punishment, Moment.RepeatedFailure, Moment.ChangedChoice, Moment.Competing,
            Moment.Restore, Moment.Reset, Moment.RepeatedReset })
        {
            Listen(moment, "engineer", evidence: moment);
        }

        Assert.Empty(Enum.GetValues<Moment>().Except(events).Except([Moment.Quiet]));
        Assert.Empty(Lines.Where(pair => !heard.Contains(pair.Value)).Select(pair => pair.Key));
        Assert.Equal(Lines.Count, heard.Count);
    }

    [Fact]
    public void LearningAndMemoryLinesNeedMatchingEvidence()
    {
        var crew = new CrewChat();
        var chance = new Random(3);
        foreach (var moment in new[] { Moment.Praise, Moment.Reward, Moment.Punishment, Moment.Competing, Moment.ChangedChoice,
            Moment.RepeatedFault, Moment.RepeatedFailure, Moment.Reset, Moment.RepeatedReset, Moment.Restore })
        {
            string role = moment == Moment.Praise ? "assistant" : "engineer";
            Assert.Null(crew.Claim(moment, 0, chance, Nearby, role));
            Assert.Null(crew.Claim(moment, 0, chance, Nearby, role, evidence: Moment.Failure));
        }

        Assert.Equal(Lines["assistant.praise"], crew.Claim(Moment.Praise, 0, chance, speaker: "assistant", evidence: Moment.Reward));
    }

    [Fact]
    public void ReplacingAnOppositeMovementOrderCanConflictEvenAfterAutoDismissal()
    {
        MovementOrders orders = default;
        Assert.False(orders.Conflict(true, false, 0));
        Assert.False(orders.Conflict(true, false, 300));
        Assert.False(orders.Conflict(false, false, 306));
        Assert.True(orders.Conflict(false, true, 312));
        Assert.False(orders.Conflict(false, true, 318));
        Assert.False(orders.Conflict(true, false, 913));
        Assert.True(orders.Conflict(true, true, 919));
    }

    [Fact]
    public void FeedbackTracksChangesInTheSubmittedExperience()
    {
        var voice = new FlySpeech(1, new CrewChat());
        var reward = new Experience(3, 3, Reward: 1);
        Assert.Equal(Moment.Quiet, voice.Feedback(reward, false));
        Assert.Equal(Moment.Quiet, voice.Feedback(reward with { Freeze = 1 }, true));
        Assert.Equal(Moment.Reward, voice.Feedback(reward, true));
        Assert.Equal(Moment.Quiet, voice.Feedback(reward, true));
        Assert.Equal(Moment.Punishment, voice.Feedback(new Experience(3, 3, Punishment: 1), true));
        Assert.Equal(Moment.Quiet, voice.Feedback(new Experience(3, 3), true));
        Assert.Equal(Moment.Quiet, voice.Feedback(new Experience(3, 0), true));
        Assert.Equal(Moment.Competing, voice.Feedback(new Experience(3, 4), true));
        Assert.Equal(Moment.Quiet, voice.Feedback(new Experience(3, 4), true));
        voice.ClearMoment();
        Assert.Equal(Moment.Competing, voice.Feedback(new Experience(3, 4), true));
    }

    [Fact]
    public void EscapeNeedsCurrentMovementAndVisibleRapidClosing()
    {
        Command drive = new() { BrainId = 1, UpdateIndex = 8, Thrust = 0.8f };
        Stimulus threat = new(17, 2f, 3f, 40f, 150f, 90f, 0.6f);
        Assert.True(FlySpeech.Alarm(drive, threat, 10));
        Assert.False(FlySpeech.Alarm(drive, null, 10));
        Assert.False(FlySpeech.Alarm(drive, threat, 24));
        Assert.False(FlySpeech.Alarm(drive with { Thrust = 0 }, threat, 10));
        Assert.False(FlySpeech.Alarm(drive with { Flags = Walk.MutedFlag }, threat, 10));
        Assert.False(FlySpeech.Alarm(drive, threat with { Contrast = 0 }, 10));
        Assert.False(FlySpeech.Alarm(drive, threat with { ClosingMps = -1 }, 10));
        Assert.False(FlySpeech.Alarm(drive, threat with { ExpansionDegPerS = 0 }, 10));
        Assert.False(FlySpeech.Alarm(drive, threat with { DistanceM = 8 }, 10));
    }

    [Fact]
    public void TheCrewCannotEchoOrSpeakOverOneAnother()
    {
        var crew = new CrewChat();
        var chance = new Random(1);
        Assert.Null(crew.Claim(Moment.Quiet, 0, chance));
        Assert.Equal(Lines["escape"], crew.Claim(Moment.Escape, 0, chance));
        Assert.Null(crew.Claim(Moment.Farewell, 2099, chance, Nearby));
        Assert.Equal(Lines["later"], crew.Claim(Moment.Farewell, 2100, chance, Nearby));
        Assert.Null(crew.Claim(Moment.Escape, 35999, chance));
        Assert.Equal(Lines["escape"], crew.Claim(Moment.Escape, 36000, chance));
        Assert.Equal(Lines["horiflying"], crew.Claim(Moment.FriendlyDeath, 38100, chance, Witness));
        Assert.Equal(Lines["mechanic.weld"], crew.Claim(Moment.Weld, 40200, chance, speaker: "mechanic"));
    }

    [Fact]
    public void MedicVisitsUseEveryEligibleLineBeforeRepeating()
    {
        var crew = new CrewChat();
        var chance = new Random(31);
        string[] ids = ["grant", "pubmed", "glass", "waiver", "withdraw", "funding"];
        var remaining = ids.Select(id => Lines[id]).ToHashSet();
        for (ulong visit = 0; visit < (ulong)ids.Length; ++visit)
        {
            string? line = crew.Claim(Moment.MeetMedic, visit * 2100, chance, Nearby, recipient: "medic");
            Assert.True(remaining.Remove(Assert.IsType<string>(line)));
        }

        Assert.Empty(remaining);
        Assert.Null(crew.Claim(Moment.MeetMedic, 35999, chance, Nearby, recipient: "medic"));
        Assert.NotNull(crew.Claim(Moment.MeetMedic, 36000, chance, Nearby, recipient: "medic"));
    }

    [Fact]
    public void WrongRolesAndMissingConditionsDoNotClaimTheCrewPause()
    {
        var crew = new CrewChat();
        var chance = new Random(2);
        Assert.Null(crew.Claim(Moment.MeetMedic, 0, chance, Nearby, recipient: "security"));
        Assert.Null(crew.Claim(Moment.MeetMedic, 0, chance, SpeechContext.Near, recipient: "medic"));
        Assert.Null(crew.Claim(Moment.MeetMedic, 0, chance, SpeechContext.Visible, recipient: "medic"));
        Assert.Null(crew.Claim(Moment.Weld, 0, chance, speaker: "engineer"));
        Assert.Null(crew.Claim(Moment.Farewell, 0, chance, Nearby | SpeechContext.Urgent));
        Assert.Null(crew.Claim(Moment.Farewell, 0, chance, Nearby | SpeechContext.Combat));
        Assert.Null(crew.Claim(Moment.FriendlyDeath, 0, chance, SpeechContext.Visible));
        Assert.Null(crew.Claim(Moment.RepairFinished, 0, chance, Nearby, "engineer", "mechanic"));
        Assert.Equal(Lines["engineer.buzz"], crew.Claim(Moment.RepairFinished, 0, chance, SpeechContext.Electrical, "engineer"));
        Assert.Equal(Lines["engineer.mechanic"], crew.Claim(Moment.RepairFinished, 2100, chance,
            Nearby | SpeechContext.Electrical, "engineer", "mechanic"));
        Assert.Equal(Lines["mechanic.lifetime"], crew.Claim(Moment.RepairFinished, 4200, chance, speaker: "mechanic"));
    }

    [Fact]
    public void LinesShareCooldownsAcrossTriggersAndConversationGroups()
    {
        var crew = new CrewChat();
        var chance = new Random(4);
        Assert.Equal(Lines["doctorate"], crew.Claim(Moment.Inspection, 0, chance));
        Assert.DoesNotContain(Lines["doctorate"], Enumerable.Range(1, 12)
            .Select(visit => crew.Claim(Moment.Idle, (ulong)visit * 2100, chance)));

        Assert.Null(crew.Claim(Moment.MeetFly, 30000, chance, Nearby));
        Assert.NotNull(crew.Claim(Moment.MeetFly, 30000, chance, Nearby | SpeechContext.Fly));
        Assert.Null(crew.Claim(Moment.MeetFly, 65999, chance, Nearby | SpeechContext.Fly));
        Assert.NotNull(crew.Claim(Moment.MeetFly, 66000, chance, Nearby | SpeechContext.Fly));
    }

    [Fact]
    public void CorpseLinesRespectTheSubjectAndTheLongerCooldown()
    {
        var crew = new CrewChat();
        var chance = new Random(9);
        const SpeechContext body = Nearby | SpeechContext.DeadNearby;
        Assert.Null(crew.Claim(Moment.Corpse, 0, chance, Nearby));
        Assert.Null(crew.Claim(Moment.Corpse, 0, chance, body | SpeechContext.Combat));

        var heard = new HashSet<string>();
        for (ulong visit = 0; visit < 11; ++visit)
        {
            var line = crew.Claim(Moment.Corpse, visit * 2100, chance, body);
            Assert.True(heard.Add(Assert.IsType<string>(line)));
        }

        Assert.Null(crew.Claim(Moment.Corpse, 36000, chance, body));
        Assert.NotNull(crew.Claim(Moment.Corpse, 36000, chance, body | SpeechContext.Male));
        Assert.Null(crew.Claim(Moment.Corpse, 107999, chance, body));
        Assert.NotNull(crew.Claim(Moment.Corpse, 108000, chance, body));
    }

    [Fact]
    public void IdleChoicesFollowTheCatalogWeights()
    {
        var chance = new Random(11);
        int rare = 0;
        for (int i = 0; i < 10000; ++i)
        {
            string? line = new CrewChat().Claim(Moment.Idle, 0, chance);
            if (line == Lines["bananas"] || line == Lines["affairs"])
            {
                ++rare;
            }
        }

        Assert.InRange(rare, 850, 1100);
    }

    [Fact]
    public void ClearingActivityKeepsBothCooldownsAndTheSpeakersRandomSequence()
    {
        int resumed = 0;

        for (ulong seed = 0; seed < 100; ++seed)
        {
            var crew = new CrewChat();
            var voice = new FlySpeech(seed, crew);
            if (voice.React(Moment.Escape, 10, true) == null)
            {
                continue;
            }

            Assert.Equal(Moment.Escape, voice.Recent(10));
            voice.ClearMoment();
            Assert.Equal(Moment.Quiet, voice.Recent(11));
            Assert.Null(voice.React(Moment.Weld, 6009, true, speaker: "mechanic"));

            var uninterrupted = new FlySpeech(seed, new CrewChat());
            Assert.NotNull(uninterrupted.React(Moment.Escape, 10, true));
            string? expected = uninterrupted.React(Moment.Weld, 6010, true, speaker: "mechanic");
            Assert.Equal(expected, voice.React(Moment.Weld, 6010, true, speaker: "mechanic"));

            if (expected != null)
            {
                ++resumed;
            }

            var chance = new Random(1);
            Assert.Null(crew.Claim(Moment.Escape, 36009, chance));
            Assert.Equal(Lines["escape"], crew.Claim(Moment.Escape, 36010, chance));
        }

        Assert.True(resumed > 0);
    }

    [Fact]
    public void ALongRunningClockCannotShortenCooldownsOrHideRecentActivity()
    {
        var crew = new CrewChat();
        var chance = new Random(2);
        Assert.NotNull(crew.Claim(Moment.Weld, ulong.MaxValue - 1, chance, speaker: "mechanic"));
        Assert.Null(crew.Claim(Moment.MeetMedic, ulong.MaxValue, chance, Nearby, recipient: "medic"));
        Assert.Null(crew.Claim(Moment.Weld, 35997, chance, speaker: "mechanic"));
        Assert.NotNull(crew.Claim(Moment.Weld, 35998, chance, speaker: "mechanic"));

        var voice = new FlySpeech(1, crew);
        Assert.Null(voice.React(Moment.FriendlyDeath, ulong.MaxValue - 1, false));
        Assert.Equal(Moment.FriendlyDeath, voice.Recent(297));
        Assert.Equal(Moment.Quiet, voice.Recent(298));
    }

    [Fact]
    public void PassingRequiresMovementAcrossTheGuardAndRearmsAtDistance()
    {
        GuardPass pass = default;
        Assert.False(pass.Cross(0, 0, 0, 0));
        Assert.False(pass.Cross(0, 0, 1, 0));
        Assert.False(pass.Cross(0, 0, -1, 0));
        Assert.False(pass.Cross(0, 0, 4, 0));
        Assert.False(pass.Cross(0, 0, 2, 0));
        Assert.False(pass.Cross(1, 0, 1, 0));
        Assert.True(pass.Cross(2.2f, 0, -0.2f, 0));
        Assert.False(pass.Cross(2.3f, 0, -0.3f, 0));
        Assert.False(pass.Cross(2.1f, 0, -0.1f, 0));
        Assert.False(pass.Cross(5, 0, -3, 0));
        Assert.False(pass.Cross(4, 0, -2, 0));
        Assert.True(pass.Cross(1.9f, 0, 0.1f, 0));
    }

    [Fact]
    public void TheGuardLineIsRareAndRespectsMute()
    {
        int spoke = 0;
        for (ulong seed = 0; seed < 1000; ++seed)
        {
            var voice = new FlySpeech(seed, new CrewChat());
            Assert.Null(voice.React(Moment.PassGuard, 1, false, Nearby, recipient: "security"));

            if (voice.React(Moment.PassGuard, 2, true, Nearby, recipient: "security") is { } line)
            {
                Assert.Equal(Lines["fruit"], line);
                ++spoke;
            }
        }

        Assert.InRange(spoke, 35, 65);
    }

    [Fact]
    public void WitnessesHaveIndependentOneInFiveChancesAndNoDelayedReplay()
    {
        int spoke = 0;
        for (ulong seed = 0; seed < 1000; ++seed)
        {
            var voice = new FlySpeech(seed, new CrewChat());
            Assert.Null(voice.React(Moment.FriendlyDeath, 0, false, Witness));
            Assert.Equal(Moment.FriendlyDeath, voice.Recent(299));
            Assert.Equal(Moment.Quiet, voice.Recent(300));

            string? line = voice.React(Moment.FriendlyDeath, 301, true, Witness);
            var fresh = new FlySpeech(seed, new CrewChat());
            Assert.Equal(line, fresh.React(Moment.FriendlyDeath, 301, true, Witness));
            if (line != null)
            {
                ++spoke;
                Assert.Equal(Lines["horiflying"], line);
                Assert.Null(voice.React(Moment.Escape, 6300, true));
            }
        }

        Assert.InRange(spoke, 170, 230);
    }

    [Fact]
    public void SimultaneousWitnessesProduceOneLineAtMost()
    {
        var crew = new CrewChat();
        int spoke = 0;
        for (ulong seed = 1; seed <= 128; ++seed)
        {
            var voice = new FlySpeech(seed, crew);
            if (voice.React(Moment.FriendlyDeath, 30, true, Witness) is not null)
            {
                ++spoke;
            }
        }

        Assert.Equal(1, spoke);
    }
}
