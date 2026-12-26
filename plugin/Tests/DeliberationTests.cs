using System;
using System.Collections.Generic;
using System.Threading;
using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class DeliberationTests
{
    private const ulong Best = 11;
    private const ulong Other = 12;

    private static ulong Decide(Deliberation mind, Option[] options, Func<Deliberation, float> brain, ulong holding = 0, bool working = false,
        HashSet<ulong>? shown = null)
    {
        for (ulong update = 0; update < 600; ++update)
        {
            if (update % 15 == 0)
            {
                mind.Refresh(options, holding, working, update);
            }

            shown?.Add(mind.Left);
            shown?.Add(mind.Right);
            var command = new Command { BrainId = 2, UpdateIndex = update, Approach = brain(mind) };
            ulong chosen = mind.Observe(command, update + 1);
            if (chosen != 0)
            {
                return chosen;
            }
        }

        return 0;
    }

    private static float Toward(Deliberation mind, ulong key, float pull) => mind.Left == key ? -pull : mind.Right == key ? pull : 0f;

    [Fact]
    public void AnOldSceneCannotDecideAndNoCommandCountsTwice()
    {
        var mind = new Deliberation();
        mind.Refresh([new Option(Best, 1f, OnLeft: true)], 0, false, 100);
        var command = new Command { BrainId = 2, Approach = -0.5f };
        Assert.Equal(0ul, mind.Observe(command with { UpdateIndex = 99 }, 107));
        Assert.Equal(0ul, mind.Observe(command with { UpdateIndex = 105 }, 107));
        Assert.Equal(0ul, mind.Observe(command with { UpdateIndex = 106 }, 107));
        Assert.Equal(0ul, mind.Observe(command with { UpdateIndex = 106 }, 108));
        Assert.Equal(Best, mind.Observe(command with { UpdateIndex = 107 }, 108));
    }

    [Fact]
    public void ASilentBrainNeverChooses()
    {
        Option[] options = [new(Best, 1f, true), new(Other, 0.2f, false, Pressing: true)];
        Assert.Equal(0ul, Decide(new Deliberation(), options, static _ => 0f));
        Assert.Equal(0ul, Decide(new Deliberation(), [options[0]], static _ => 0f));
        Assert.Equal(0ul, Decide(new Deliberation(), options, static _ => 0f, holding: Other));
    }

    [Fact]
    public void AnEscapingMutedOrStaleBrainCannotChoose()
    {
        var ready = new Command { BrainId = 2, Approach = -5f, UpdateIndex = 100 };
        Command[] blocked = [ready with { Thrust = 0.05f }, ready with { Flags = Walk.MutedFlag }, ready with { BrainId = 0 },
            ready with { UpdateIndex = 84 }, ready with { UpdateIndex = 102 }];

        foreach (var command in blocked)
        {
            Assert.Equal(0ul, Offered().Observe(command, 101));
        }

        Assert.Equal(Best, Offered().Observe(ready, 101));

        static Deliberation Offered()
        {
            var mind = new Deliberation();
            mind.Refresh([new Option(Best, 1f, OnLeft: true)], 0, false, 70);
            return mind;
        }
    }

    [Fact]
    public void TheBrainMayRefuseTheStrongestOffer()
    {
        Option[] options = [new(Best, 1f, true), new(Other, 0.3f, false)];
        Assert.Equal(Other, Decide(new Deliberation(), options, static mind => Toward(mind, Other, 0.3f)));
        Assert.Equal(Best, Decide(new Deliberation(), options, static mind => Toward(mind, Best, 0.3f)));
    }

    [Fact]
    public void LeavingAJobTakesMoreEvidenceThanPickingOne()
    {
        Option[] options = [new(Best, 0.8f, true), new(Other, 0.8f, false)];
        static float Lean(Deliberation mind) => Toward(mind, Other, 0.008f);
        Assert.Equal(Other, Decide(new Deliberation(), options, Lean));
        Assert.Equal(0ul, Decide(new Deliberation(), options, Lean, holding: Best));
        Assert.Equal(Other, Decide(new Deliberation(), options, static mind => Toward(mind, Other, 0.1f), holding: Best));
    }

    [Fact]
    public void EveryOfferIsShownToABrainThatKeepsItsJob()
    {
        Option[] options = [new(1, 0.8f, true), new(2, 0.7f, false), new(3, 0.7f, true), new(4, 0.6f, false), new(5, 0.5f, true), new(6, 0.4f, false)];
        var shown = new HashSet<ulong>();
        Assert.Equal(0ul, Decide(new Deliberation(), options, static mind => Toward(mind, 1, 0.3f), holding: 1, shown: shown));
        Assert.True(shown.IsSupersetOf(new ulong[] { 1, 2, 3, 4, 5, 6 }));
    }

    [Fact]
    public void OnlyPressingOffersInterruptWork()
    {
        Option[] options = [new(1, 0.6f, true), new(2, 1f, false), new(3, 0.5f, false, Pressing: true)];
        var shown = new HashSet<ulong>();
        Assert.Equal(0ul, Decide(new Deliberation(), options, static mind => Toward(mind, 1, 0.3f), holding: 1, working: true, shown: shown));
        Assert.True(shown.SetEquals(new ulong[] { 0, 1, 3 }));
    }

    [Fact]
    public void AnEmergencyReplacesTheOfferButNotTheChoice()
    {
        var mind = new Deliberation();
        mind.Refresh([new Option(Other, 0.8f, true)], Other, true, 0);
        Option[] emergency = [new(Best, 1f, false)];
        Assert.Equal(0ul, Decide(mind, emergency, static _ => 0f, working: true));
        Assert.Equal(0ul, mind.Left);
        Assert.Equal(Best, mind.Right);

        mind.Clear();
        Assert.Equal(Best, Decide(mind, emergency, static scene => Toward(scene, Best, 0.3f), working: true));
    }

    [Fact]
    public void ARejectedOfferStaysRejectedUntilItImproves()
    {
        Option[] options = [new(Best, 0.7f, true), new(Other, 0.7f, false)];
        var mind = new Deliberation();
        Assert.Equal(Other, Decide(mind, options, static m => Toward(m, Other, 0.4f)));
        mind.Clear();
        mind.Refresh(options, Other, false, 0);
        Assert.True(mind.Comparing);
        Assert.Equal(Best, Decide(mind, options, static m => Toward(m, Best, 0.4f), holding: Other));
        mind.Clear();
        mind.Refresh(options, Best, false, 700);
        Assert.False(mind.Comparing);
        mind.Refresh(options, Best, false, 900);
        Assert.False(mind.Comparing);
        mind.Refresh([options[0], options[1] with { Strength = 0.9f }], Best, false, 915);
        Assert.True(mind.Comparing);
    }

    [Fact]
    public void ANewOfferIsStillWeighedAgainstAFreshPick()
    {
        Option[] options = [new(Best, 0.7f, true), new(Other, 0.7f, false)];
        var mind = new Deliberation();
        Assert.Equal(Best, Decide(mind, options, static m => Toward(m, Best, 0.4f)));
        mind.Clear();
        HashSet<ulong> shown = new();
        Assert.Equal(0ul, Decide(mind, [.. options, new Option(13, 0.7f, false)], static m => Toward(m, Best, 0.4f), holding: Best, shown: shown));
        Assert.Contains(13ul, shown);
    }

    [Fact]
    public void AHeldJobIsOnlyRecalledAgainstARival()
    {
        Option job = new(Best, 0.8f, true, Cue: 21);
        Option rival = new(Other, 0.8f, false, Cue: 22);
        var mind = new Deliberation();
        mind.Refresh([job], 0, false, 0);
        Assert.Equal(new Experience(21, 21), mind.Recall);
        mind.Refresh([job], Best, false, 15);
        Assert.Equal(default(Experience), mind.Recall);
        mind.Refresh([job, rival], Best, false, 30);
        Assert.Equal(mind.Left == Best ? new Experience(21, 22) : new Experience(22, 21), mind.Recall);
    }

    [Theory]
    [Trait("Data", "Graph")]
    [InlineData(401ul)]
    [InlineData(8694907532018693178ul)]
    public void ALongJobKeepsWhatTheBrainLearned(ulong seed)
    {
        const uint familiar = 14576709;
        const uint unfamiliar = 2337212;
        using var engine = Load(seed);
        for (int lesson = 0; lesson < 4; ++lesson)
        {
            Run(engine, new CrewStimulus(0f, 0f, false, new Experience(familiar, familiar)));
            Rest(engine, 2);
            Run(engine, new CrewStimulus(0f, 0f, false, new Experience(0, 0, Reward: 3)));
            Rest(engine, 174);
        }

        Option job = new(Best, 0.8f, true, Cue: familiar);
        var mind = new Deliberation();
        for (int update = 0; update < 1800; ++update)
        {
            if (update % 15 == 0)
            {
                mind.Refresh([job], Best, false, engine.UpdateIndex);
            }

            Look(engine, mind);
        }

        Rest(engine, 120);
        Assert.Equal(Best, Settle(engine, [job, new(Other, 0.8f, false, Cue: unfamiliar)], 300));
    }

    [Theory]
    [Trait("Data", "Graph")]
    [InlineData(401ul)]
    [InlineData(402ul)]
    [InlineData(7321383859618567794ul)]
    [InlineData(8694907532018693178ul)]
    public void ARealBrainSettlesOnTheBestOffer(ulong seed)
    {
        Assert.Equal(Best, Settle(seed, [new(Best, 1f, true), new(Other, 0.4f, false)]));
        Assert.Equal(Best, Settle(seed, [new(Other, 0.4f, true), new(Best, 1f, false)]));
        Assert.Equal(Best, Settle(seed, [new(Best, 0.9f, true), new(Other, 0.7f, false)]));
        Assert.Equal(Best, Settle(seed, [new(Best, 0.9f, true), new(2, 0.7f, false), new(3, 0.7f, true), new(4, 0.6f, false),
            new(5, 0.5f, true), new(6, 0.5f, false)]));
    }

    [Theory]
    [Trait("Data", "Graph")]
    [InlineData(401ul, true)]
    [InlineData(402ul, false)]
    public void ARealBrainTakesALoneOffer(ulong seed, bool left) => Assert.Equal(Best, Settle(seed, [new(Best, 0.4f, left)]));

    private static BrainEngine Load(ulong seed)
    {
        var engine = BrainEngine.Load(Environment.GetEnvironmentVariable("FBT_GRAPH")!);
        engine.StartBrain(seed);
        return engine;
    }

    private static Command Run(BrainEngine engine, CrewStimulus stimulus)
    {
        Command? current = null;
        Assert.True(engine.Submit(1, null, stimulus));
        Assert.True(SpinWait.SpinUntil(() => (current = engine.Poll()).HasValue, TimeSpan.FromSeconds(5)));
        return current!.Value;
    }

    private static Command Look(BrainEngine engine, Deliberation mind) =>
        Run(engine, new CrewStimulus(mind.LeftStrength, mind.RightStrength, false, mind.Recall));

    private static void Rest(BrainEngine engine, int updates)
    {
        for (int update = 0; update < updates; ++update)
        {
            Run(engine, default);
        }
    }

    private static ulong Settle(ulong seed, Option[] options)
    {
        using var engine = Load(seed);
        Rest(engine, 60);
        return Settle(engine, options, 600);
    }

    private static ulong Settle(BrainEngine engine, Option[] options, int updates)
    {
        var mind = new Deliberation();
        ulong holding = 0;
        ulong scan = 0;
        for (int update = 0; update < updates; ++update)
        {
            if (engine.UpdateIndex >= scan)
            {
                mind.Refresh(options, holding, false, engine.UpdateIndex);
                scan = engine.UpdateIndex + 15;
            }

            ulong chosen = mind.Observe(Look(engine, mind), engine.UpdateIndex);
            if (chosen != 0)
            {
                holding = chosen;
                scan = 0;
                mind.Clear();
            }
        }

        return holding;
    }
}
