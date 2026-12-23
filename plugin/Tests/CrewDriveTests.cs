using System;
using System.Threading;
using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class CrewDriveTests
{
    private static Command Ready => new() { BrainId = 2, Approach = -0.5f, ActHz = 65f, UpdateIndex = 100 };

    [Fact]
    public void WaitsForAChoiceFromTheCurrentScene()
    {
        Assert.Equal(-1, CrewDrive.Choose(Ready, 94, 101));
        Assert.Equal(0, CrewDrive.Choose(Ready, 95, 101));
        Assert.Equal(0, CrewDrive.Choose(Ready, 102, 102));
        Assert.Equal(0, CrewDrive.Choose(Ready with { Approach = -0.04f }, 90, 101));
        Assert.Equal(1, CrewDrive.Choose(Ready with { Approach = 0.25f }, 90, 101));
    }

    [Fact]
    public void ContactMustBeCurrentAndSustained()
    {
        Assert.False(CrewDrive.Act(Ready, 101, 101, false));
        Assert.True(CrewDrive.Act(Ready, 100, 101, false));
        Assert.False(CrewDrive.Act(Ready with { ActHz = 20f }, 100, 101, false));
        Assert.True(CrewDrive.Act(Ready with { ActHz = 15f }, 100, 101, true));
        Assert.False(CrewDrive.Act(Ready with { ActHz = 10f }, 100, 101, true));
    }

    [Fact]
    public unsafe void OnlyADirectedEscapeCanInterruptWork()
    {
        var walk = new Walk();
        Command pulse = Ready with { Thrust = 1f };
        pulse.Lc4Hz[0] = 50;
        var drive = walk.StepCrew(pulse, 101, out float movement);
        Assert.Equal(0f, movement);
        Assert.True(CrewDrive.Act(drive, 90, 101, true));
        Assert.Equal(1f, pulse.Thrust);

        drive = walk.StepCrew(pulse with { Turn = -0.3f }, 101, out movement);
        Assert.Equal(-1f, movement);
        Assert.False(CrewDrive.Act(drive, 90, 101, true));

        drive = walk.StepCrew(pulse with { Thrust = 0.2f }, 102, out movement);
        Assert.Equal(-0.2f, movement);
        Assert.False(CrewDrive.Act(drive, 90, 102, true));

        drive = walk.StepCrew(Ready, 103, out movement);
        Assert.Equal(0f, movement);
        Assert.True(CrewDrive.Act(drive, 90, 103, false));
    }

    [Fact]
    public unsafe void EscapeRequiresRecentSensoryEvidence()
    {
        var walk = new Walk();
        Command background = Ready with { Thrust = 1f, Turn = 1f };
        Assert.Equal(0f, walk.StepCrew(background, 101, out _).Thrust);
        Command alarm = background;
        alarm.Lplc2Hz[0] = 15f;
        Assert.Equal(1f, walk.StepCrew(alarm, 101, out _).Thrust);
        Assert.Equal(1f, walk.StepCrew(background with { UpdateIndex = 145 }, 146, out _).Thrust);
        Assert.Equal(0f, walk.StepCrew(background with { UpdateIndex = 191 }, 192, out _).Thrust);
        walk.StepCrew(alarm, 101, out _);
        walk.StepCrew(default, 102, out _);
        Assert.Equal(0f, walk.StepCrew(background, 103, out _).Thrust);
    }

    [Fact]
    public void ARepairNeedsAnImpulseAndOnlyContinuesWhileResponsiveOrMakingProgress()
    {
        ulong until = 0;
        var quiet = Ready with { ActHz = 0f };
        Assert.False(CrewDrive.Sustain(quiet, 80, 101, false, true, ref until));
        Assert.True(CrewDrive.Sustain(Ready, 80, 101, false, false, ref until));
        Assert.True(CrewDrive.Sustain(quiet with { UpdateIndex = 188 }, 80, 189, true, false, ref until));
        Assert.False(CrewDrive.Sustain(quiet with { UpdateIndex = 189 }, 80, 190, true, false, ref until));
        Assert.True(CrewDrive.Sustain(quiet with { UpdateIndex = 189 }, 80, 190, true, true, ref until));
        Assert.False(CrewDrive.Sustain(quiet with { UpdateIndex = 189, Thrust = 1f }, 80, 190, true, true, ref until));
        Assert.Equal(0ul, until);
        Assert.False(CrewDrive.Sustain(quiet with { UpdateIndex = 189 }, 80, 210, true, true, ref until));
        Assert.False(CrewDrive.Sustain(Ready, 101, 101, true, true, ref until));
    }

    [Theory]
    [Trait("Data", "Graph")]
    [InlineData(401ul)]
    [InlineData(7321383859618567794ul)]
    [InlineData(8694907532018693178ul)]
    public void SustainedWorkUsesIntermittentContactWithoutUnprovokedEscape(ulong seed)
    {
        using var engine = Load(seed);
        ulong until = 0;
        Command drive = default;
        bool acting = false;
        for (int tick = 0; tick < 960; tick++)
        {
            bool offered = CrewDrive.OfferContact((ulong)tick, acting);
            drive = Run(engine, new CrewStimulus(0f, 0f, offered, new Experience(4, 4)), 1);
            acting = CrewDrive.Sustain(drive, 0, engine.UpdateIndex, acting, acting && tick > 60, ref until);
            Assert.Equal(0u, drive.GiantFiberSpikes);
            if (tick > 30)
            {
                Assert.True(acting, $"contact lost at {tick}, {drive.ActHz} Hz");
            }
        }
    }

    [Fact]
    public void EscapeMuteAndExpiredCommandsInterruptWork()
    {
        Command[] blocked = [Ready with { Thrust = 0.05f }, Ready with { Flags = Walk.MutedFlag }, Ready with { BrainId = 0 },
            Ready with { UpdateIndex = 84 }, Ready with { UpdateIndex = 102 }];

        foreach (var command in blocked)
        {
            Assert.Equal(0, CrewDrive.Choose(command, 70, 101));
            Assert.False(CrewDrive.Act(command, 70, 101, true));
        }
    }

    [Theory]
    [Trait("Data", "Graph")]
    [InlineData(1, -1)]
    [InlineData(-1, 1)]
    public void WorkResumesAfterEscapeAndStopsAfterContact(int threat, int target)
    {
        using var engine = Load(401);
        var walk = new Walk();
        var looming = new Stimulus(3, 2f, 3f, 40f, 150f, threat * 30f, 1f);
        var cue = new CrewStimulus(target < 0 ? 1f : 0f, target > 0 ? 1f : 0f, false);
        var approach = Run(engine, cue, 18);
        Assert.Equal(target, CrewDrive.Choose(approach, 0, engine.UpdateIndex));

        var escape = Run(engine, cue, 60, looming);
        Assert.Equal(-threat, MathF.Sign(walk.Step(escape, engine.UpdateIndex)));
        walk.StepCrew(escape, engine.UpdateIndex, out float movement);
        Assert.Equal(-threat, MathF.Sign(movement));
        Assert.Equal(0, CrewDrive.Choose(escape, 0, engine.UpdateIndex));

        var returned = Run(engine, cue, 135);
        Assert.Equal(0f, walk.Step(returned, engine.UpdateIndex));
        Assert.Equal(target, CrewDrive.Choose(returned, 78, engine.UpdateIndex));

        ulong contact = engine.UpdateIndex;
        var action = Run(engine, new CrewStimulus(0f, 0f, true), 120);
        Assert.True(CrewDrive.Act(action, contact, engine.UpdateIndex, false));

        var idle = Run(engine, default, 45);
        Assert.False(CrewDrive.Act(idle, contact, engine.UpdateIndex, true));
        Assert.Equal(0f, idle.Approach);
        Assert.Equal(0f, idle.Thrust);
    }

    [Fact]
    [Trait("Data", "Graph")]
    public void SeparateBrainsHaveIndependentGoalsAndMuteState()
    {
        using var first = Load(401);
        using var second = Load(402);
        var left = Run(first, new CrewStimulus(1f, 0.4f, false), 30);
        var right = Run(second, new CrewStimulus(0.4f, 1f, false), 30);
        Assert.Equal(-1, CrewDrive.Choose(left, 0, first.UpdateIndex));
        Assert.Equal(1, CrewDrive.Choose(right, 0, second.UpdateIndex));

        first.Mute(true);
        var contact = new CrewStimulus(0f, 0f, true);
        Assert.Equal(0f, Run(first, contact, 15).ActHz);
        Assert.True(Run(second, contact, 15).ActHz > 20f);
    }

    private static BrainEngine Load(ulong seed)
    {
        var engine = BrainEngine.Load(Environment.GetEnvironmentVariable("FBT_GRAPH")!);
        engine.StartBrain(seed);

        return engine;
    }

    private static Command Run(BrainEngine engine, CrewStimulus cue, int updates, Stimulus? seen = null)
    {
        Command? current = null;
        for (int tick = 0; tick < updates; ++tick)
        {
            Assert.True(engine.Submit(1, seen, cue));
            Assert.True(SpinWait.SpinUntil(() => (current = engine.Poll()).HasValue, TimeSpan.FromSeconds(5)));
        }

        return current!.Value;
    }
}
