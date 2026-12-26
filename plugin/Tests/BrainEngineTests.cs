using System;
using System.Threading;
using Xunit;

namespace FlyBrainTrauma.Tests;

[Trait("Data", "Graph")]
public sealed class BrainEngineTests : IDisposable
{
    private readonly BrainEngine engine = BrainEngine.Load(Environment.GetEnvironmentVariable("FBT_GRAPH") ?? throw new InvalidOperationException("Set FBT_GRAPH to the converted graph."));

    public BrainEngineTests() => engine.StartBrain(seed: 11);

    public void Dispose() => engine.Dispose();

    [Fact]
    public void ParsesBackendSelectionWithoutGuessing()
    {
        Assert.Equal(1u, BrainBatch.ChooseBackend(null));
        Assert.Equal(1u, BrainBatch.ChooseBackend(" CPU "));
        Assert.Equal(2u, BrainBatch.ChooseBackend("hip"));
        Assert.Equal(3u, BrainBatch.ChooseBackend("auto"));
        Assert.Equal(4u, BrainBatch.ChooseBackend(" Metal "));
        Assert.Throws<ArgumentException>(() => BrainBatch.ChooseBackend("invalid"));
        Assert.Equal(216, System.Runtime.InteropServices.Marshal.SizeOf<DeviceReading>());
    }

    private Command WaitForCommand()
    {
        Command? command = null;
        Assert.True(SpinWait.SpinUntil(() => (command = engine.Poll()).HasValue, TimeSpan.FromSeconds(5)));
        Assert.Equal(engine.UpdateIndex - 1, command!.Value.UpdateIndex);
        return command.Value;
    }

    private Command Watch(Stimulus? seen, int updates, CrewStimulus crew = default)
    {
        Command last = default;
        for (int update = 0; update < updates; update++)
        {
            Assert.True(engine.Submit(round: 1, seen, crew));
            last = WaitForCommand();
        }

        return last;
    }

    private static Stimulus Rushing(float bearing) => new(3, 2f, 3f, 28f, 40f, bearing, 0.8f);

    private Command Present(CrewStimulus crew, Stimulus? seen = null) => Watch(seen, 18, crew);

    [Theory]
    [InlineData(1f, 0f, -1)]
    [InlineData(0f, 1f, 1)]
    public void ApproachesTheTargetAndActsOnContact(float left, float right, int side)
    {
        Command approach = Present(new CrewStimulus(left, right, false));
        Assert.Equal(side, MathF.Sign(approach.Approach));
        Assert.Equal(0f, approach.Thrust);
        Assert.True(approach.ActHz < 20f);

        Command contact = Present(new CrewStimulus(0f, 0f, true));
        Assert.True(contact.ActHz > 20f);
    }

    [Theory]
    [InlineData(1f, 0f, -1)]
    [InlineData(0f, 1f, 1)]
    [InlineData(1f, 0.4f, -1)]
    [InlineData(0.4f, 1f, 1)]
    public void TracksAnotherTargetWhileActing(float left, float right, int side)
    {
        Command mixed = Present(new CrewStimulus(left, right, true));
        Assert.Equal(side, MathF.Sign(mixed.Approach));
        Assert.True(mixed.ActHz > 20f);
        Assert.Equal(0f, mixed.Thrust);
    }

    [Fact]
    public void SteadyPainDoesNotFreezeAWayOut()
    {
        const uint burn = 61;
        const uint exit = 0x51;
        ulong until = 0;
        float pull = 0f;
        for (int update = 0; update < 120; ++update)
        {
            var experience = CrewDrive.Hurts(true, engine.UpdateIndex, ref until) ? new Experience(burn, burn, 0, 3) : new Experience(exit, exit, 0, 0);
            Command command = Watch(null, 1, new CrewStimulus(0f, 0.9f, false, experience));
            pull += update < 60 ? 0f : command.Approach;
        }

        Assert.True(pull > 2f);
    }

    [Theory]
    [InlineData(1f, 0f, -90f)]
    [InlineData(0f, 1f, 90f)]
    public void ATargetDoesNotHideAnApproachingThreat(float left, float right, float bearing)
    {
        Command escape = Present(new CrewStimulus(left, right, false), Rushing(bearing));
        Assert.True(escape.Thrust > 0f);
        Assert.Equal(-MathF.Sign(bearing), MathF.Sign(escape.Turn));
    }

    [Fact]
    public void MutingSuppressesBothCrewChannels()
    {
        engine.Mute(true);
        Command approach = Present(new CrewStimulus(0f, 1f, false));
        Assert.True(approach.SliceSpikes > 0);
        Assert.Equal(0f, approach.Approach);

        Command contact = Present(new CrewStimulus(0f, 0f, true));
        Assert.True(contact.SliceSpikes > 0);
        Assert.Equal(0f, contact.ActHz);
    }

    [Theory]
    [InlineData(90f, -1)]
    [InlineData(-90f, 1)]
    public void RunsAwayFromTheSideThatLooms(float bearing, int side)
    {
        Command command = Watch(Rushing(bearing), 90);

        Assert.Equal(side, MathF.Sign(new Walk().Step(command, engine.UpdateIndex)));
        Assert.True(command.SliceSpikes > 0);
    }

    [Theory]
    [InlineData(5f, -3f, -1)]
    [InlineData(-5f, 3f, 1)]
    [InlineData(1f, 3f, 0)]
    [InlineData(1.5f, 0f, 0)]
    public void ReactsToAPersonTheWayACrewmateShould(float start, float speed, int side)
    {
        const float tick = 1f / 60f;
        var field        = new LoomingField();
        Command last     = default;
        for (int update = 0; update < 75; update++)
        {
            Sighting person = new(3, start + speed * update * tick, 0f, 0.42f, true);
            engine.Submit(round: 1, field.Update([person], tick));
            last = WaitForCommand();
        }

        Assert.Equal(side, MathF.Sign(new Walk().Step(last, engine.UpdateIndex)));
    }

    [Fact]
    public void RunsInOneGoFromSomeoneWhoKeepsComing()
    {
        const float tick = 1f / 60f;
        var field        = new LoomingField();
        var walk         = new Walk();
        Command last     = default;
        float body       = 0f;
        float person     = 6f;
        float previous   = 0f;
        int changes      = 0;
        for (int update = 0; update < 240; update++)
        {
            person = MathF.Max(person - 3f * tick, body + 1f);
            engine.Submit(round: 1, field.Update([new Sighting(3, person - body, 0f, 0.42f, true)], tick));
            last        = WaitForCommand();
            float speed = walk.Step(last, engine.UpdateIndex);
            changes    += MathF.Sign(speed) != MathF.Sign(previous) ? 1 : 0;
            previous    = speed;
            body       += speed * 3.5f * tick;
        }

        Assert.True(body < -2f, $"moved {body} m");
        Assert.InRange(changes, 1, 4);
    }

    [Fact]
    public void StaysPutWithNothingToSee() => Assert.Equal(0f, new Walk().Step(Watch(null, 60), engine.UpdateIndex));

    [Fact]
    public void AMutedBrainStaysPutAndRunsAgainOnceUnmuted()
    {
        engine.Mute(true);
        Assert.Equal(0f, new Walk().Step(Watch(Rushing(90f), 60), engine.UpdateIndex));

        engine.Mute(false);
        Assert.True(new Walk().Step(Watch(Rushing(90f), 60), engine.UpdateIndex) < 0f);
    }

    [Fact]
    public void ANewBrainStartsCalm()
    {
        Watch(Rushing(90f), 60);
        engine.StartBrain(seed: 12);

        Assert.Equal(0f, new Walk().Step(Watch(null, 10), engine.UpdateIndex));
    }

    [Fact]
    public void RousingOneBrainLeavesTheOthersAlone()
    {
        using var batch = BrainBatch.Load(Environment.GetEnvironmentVariable("FBT_GRAPH")!);
        using var stalled = batch.StartBrain(seed: 11);
        using var busy = batch.StartBrain(seed: 12);
        stalled.Rouse();
        for (int update = 0; update < 30; update++)
        {
            stalled.Observe(null, new CrewStimulus(0.6f, 0f, false));
            busy.Observe(null, new CrewStimulus(0.6f, 0f, false));
            batch.Submit(round: 7);
        }

        WaitForBatch(batch, stalled);
        Assert.Equal(1u, stalled.Discharges);
        Assert.Equal(0u, busy.Discharges);
    }

    [Fact]
    public void AFullRingPreservesEveryStepAndInput()
    {
        using var batch = BrainBatch.Load(Environment.GetEnvironmentVariable("FBT_GRAPH")!);
        using var first = batch.StartBrain(seed: 11);
        using var second = batch.StartBrain(seed: 12);
        using var muted = batch.StartBrain(seed: 13);
        muted.Mute(true);
        for (int update = 0; update < 60; update++)
        {
            Stimulus? seen = update % 5 == 0 ? null : Rushing(update < 30 ? -90f : 90f);
            first.Observe(seen);
            second.Observe(Rushing(-90f));
            muted.Observe(Rushing(90f));
            batch.Submit(round: 7);
        }

        WaitForBatch(batch, first);
        Assert.Equal(60ul, batch.UpdateIndex);
        Stats stats = batch.Statistics();
        Assert.True(stats.FramesRefused > 0);
        Assert.Equal(60ul, stats.FramesSubmitted);
        Assert.Equal(2000ul, stats.StepsCompleted);
        Assert.Equal(180ul, stats.CommandsPublished);
        Assert.Equal(0ul, stats.CommandsDropped);
        Assert.Equal(0ul, stats.RecordsRejected);
        foreach (var slot in new[] { first, second, muted })
        {
            Command command = slot.Latest!.Value;
            Assert.Equal(slot.Id, command.BrainId);
            Assert.Equal(slot.Id, command.BodyHandle);
            Assert.Equal(7u, command.RoundEpoch);
            Assert.Equal(59ul, command.UpdateIndex);
            Assert.Equal(60ul, command.Sequence);
            Assert.Equal(2000ul, command.NeuralStep);
        }

        Assert.True(first.Latest!.Value.Turn < 0f);
        Assert.True(second.Latest!.Value.Turn > 0f);
        Assert.Equal(0f, muted.Latest!.Value.Thrust);
        Command reference = default;
        for (int update = 0; update < 60; ++update)
        {
            engine.Submit(7, update % 5 == 0 ? null : Rushing(update < 30 ? -90f : 90f));
            reference = WaitForCommand();
        }

        Assert.Equal(reference.SliceSpikes, first.Latest.Value.SliceSpikes);
        Assert.Equal(reference.GiantFiberSpikes, first.Latest.Value.GiantFiberSpikes);
        Assert.Equal(reference.Turn, first.Latest.Value.Turn);
        Assert.Equal(reference.Thrust, first.Latest.Value.Thrust);
    }

    [Fact]
    public void EveryCrewMemberGetsItsOwnSlice()
    {
        int count = int.Parse(Environment.GetEnvironmentVariable("FBT_TEST_BRAINS") ?? "4");
        Assert.InRange(count, 1, BrainBatch.MaxBrains);
        using var batch = BrainBatch.Load(Environment.GetEnvironmentVariable("FBT_GRAPH")!);
        var slots = new BrainBatch.Slot[count];
        for (int i = 0; i < count; ++i)
        {
            slots[i] = batch.StartBrain((ulong)i + 1);
        }

        if (count == BrainBatch.MaxBrains)
        {
            Assert.Throws<InvalidOperationException>(() => batch.StartBrain(513));
        }

        for (int update = 0; update < 3; ++update)
        {
            for (int i = 0; i < count; ++i)
            {
                slots[i].Observe(Rushing(i % 2 == 0 ? -90f : 90f));
            }
            batch.Submit(1);
        }

        WaitForBatch(batch, slots[^1]);
        Stats stats = batch.Statistics();
        Assert.Equal(3ul, stats.FramesSubmitted);
        Assert.Equal(100ul, stats.StepsCompleted);
        Assert.Equal(3ul * (ulong)count, stats.CommandsPublished);
        Assert.Equal(0ul, stats.CommandsDropped);
        Assert.Equal(0ul, stats.RecordsRejected);
        for (int i = 0; i < count; ++i)
        {
            Command command = slots[i].Latest!.Value;
            Assert.Equal((ulong)i + 1, command.BrainId);
            Assert.Equal(command.BrainId, command.BodyHandle);
            Assert.Equal(3ul, command.Sequence);
            Assert.Equal(100ul, command.NeuralStep);
            Assert.Equal(0u, command.Flags);
        }
    }

    [Fact]
    public void ANewSlotDoesNotInheritQueuedFramesOrItsPredecessorsCommands()
    {
        using var batch = BrainBatch.Load(Environment.GetEnvironmentVariable("FBT_GRAPH")!);
        using var first = batch.StartBrain(seed: 11);
        using var second = batch.StartBrain(seed: 12);
        first.Observe(Rushing(90f));
        batch.Submit(1);
        batch.Submit(1);
        first.Dispose();
        using var replacement = batch.StartBrain(seed: 13);
        batch.Submit(1);
        WaitForBatch(batch, second);
        Assert.Null(first.Latest);
        Assert.NotEqual(first.Id, replacement.Latest!.Value.BrainId);
        Assert.Equal(1ul, replacement.Latest.Value.Sequence);
        Assert.Equal(36ul, replacement.Latest.Value.NeuralStep);
        Assert.Equal(3ul, second.Latest!.Value.Sequence);
        Assert.Equal(100ul, second.Latest.Value.NeuralStep);
        batch.Poll();
        Assert.Null(second.Latest);
        Assert.Null(replacement.Latest);
    }

    [Fact]
    public void ResetReplaysTheOriginalSeedAndDecoderFromRest()
    {
        var contact = new CrewStimulus(1f, 0.5f, true);
        var replay = new Command[30];
        for (int i = 0; i < replay.Length; ++i)
        {
            replay[i] = Watch(i < 12 ? Rushing(90f) : null, 1, contact);
        }

        Assert.True(replay[^1].NeuralStep > 0);
        for (int reset = 0; reset < 3; ++reset)
        {
            engine.Reset();
            Assert.Null(engine.Poll());
            for (int i = 0; i < replay.Length; ++i)
            {
                Command actual = Watch(i < 12 ? Rushing(90f) : null, 1, contact);
                Command expected = replay[i];
                Assert.Equal(expected.Sequence, actual.Sequence);
                Assert.Equal(expected.BrainId, actual.BrainId);
                Assert.Equal(expected.NeuralStep, actual.NeuralStep);
                Assert.Equal(expected.SliceSpikes, actual.SliceSpikes);
                Assert.Equal(expected.GiantFiberSpikes, actual.GiantFiberSpikes);
                Assert.Equal(expected.Thrust, actual.Thrust);
                Assert.Equal(expected.Turn, actual.Turn);
                Assert.Equal(expected.Approach, actual.Approach);
                Assert.Equal(expected.ActHz, actual.ActHz);
            }
        }
    }

    [Fact]
    public void SelectiveAndBulkResetClearOnlyTheirOwnPendingInputAndCommands()
    {
        using var batch = BrainBatch.Load(Environment.GetEnvironmentVariable("FBT_GRAPH")!);
        using var first = batch.StartBrain(seed: 401);
        using var second = batch.StartBrain(seed: 402);
        first.Observe(Rushing(90f));
        second.Observe(Rushing(-90f));
        batch.Submit(2);
        first.Observe(Rushing(-90f));
        batch.Submit(2);
        first.Observe(Rushing(90f), new CrewStimulus(1f, 0f, true));
        second.Observe(Rushing(-90f), new CrewStimulus(0f, 1f, true));

        first.Reset();
        batch.Poll();
        Assert.Null(first.Latest);
        Assert.Equal(2ul, second.Latest!.Value.Sequence);
        batch.Submit(2);
        WaitForBatch(batch, second);
        Command cleared = first.Latest!.Value;
        Assert.Equal(1ul, cleared.Sequence);
        Assert.Equal(36ul, cleared.NeuralStep);
        Assert.Equal(0u, cleared.SliceSpikes);
        Assert.Equal(2u, cleared.Flags);
        Assert.Equal(3ul, second.Latest!.Value.Sequence);
        Assert.True(second.Latest.Value.SliceSpikes > 0);
        Assert.Equal(100ul, second.Latest.Value.NeuralStep);

        second.Mute(true);
        first.Observe(Rushing(90f));
        second.Observe(null, new CrewStimulus(0f, 1f, true));
        batch.ResetAll();
        batch.ResetAll();
        Assert.Null(first.Latest);
        Assert.Null(second.Latest);
        batch.Submit(2);
        WaitForBatch(batch, first);
        Assert.Equal(1ul, first.Latest!.Value.Sequence);
        Assert.Equal(1ul, second.Latest!.Value.Sequence);
        Assert.Equal(2u, first.Latest.Value.Flags);
        Assert.Equal(3u, second.Latest.Value.Flags);
        Assert.Equal(0u, first.Latest.Value.SliceSpikes);
        Assert.Equal(0u, second.Latest.Value.SliceSpikes);
        Assert.Equal(132ul, batch.Statistics().StepsCompleted);
    }

    [Fact]
    public void HudCombinesTheEntireCommandQueueWithoutChangingTheSimulation()
    {
        using var batch = BrainBatch.Load(Environment.GetEnvironmentVariable("FBT_GRAPH")!);
        using var first = batch.StartBrain(seed: 41);
        using var second = batch.StartBrain(seed: 77);
        first.Sample();
        second.Sample();
        using var control = BrainBatch.Load(Environment.GetEnvironmentVariable("FBT_GRAPH")!);
        using var reference = control.StartBrain(seed: 41);
        var expected = new SpikeWindow();

        for (int i = 0; i < 6; ++i)
        {
            var seen = i == 0 ? Rushing(90f) : (Stimulus?)null;
            first.Observe(seen);
            batch.Submit(1);
            reference.Observe(seen);
            control.Submit(1);
            WaitForBatch(control, reference);
            expected.Add(reference.Latest!.Value);
        }

        WaitForBatch(batch, second);
        var measured = first.Sample();
        Assert.Equal(6u, measured.Slices);
        Assert.Equal(200u, measured.Steps);
        Assert.Equal(200ul, measured.End);
        Assert.Equal(expected.Spikes, measured.Spikes);
        Assert.Equal(expected.Giant, measured.Giant);
        Assert.Equal(expected.Lc4Right, measured.Lc4Right);
        Assert.True(measured.Lc4Right > 0);
        Assert.Equal(0u, first.Sample().Steps);
        first.Reset();
        Assert.Equal(0u, first.Sample().Steps);
        var other = second.Sample();
        Assert.Equal(200u, other.Steps);
        Assert.Equal(0f, other.Lc4Right);
    }

    private static void WaitForBatch(BrainBatch batch, BrainBatch.Slot slot)
    {
        Assert.True(SpinWait.SpinUntil(() =>
        {
            batch.Poll();
            return slot.Latest?.UpdateIndex == batch.UpdateIndex - 1;
        }, TimeSpan.FromSeconds(60)));
    }
}
