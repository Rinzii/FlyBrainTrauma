using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Xml.Linq;
using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class BrainStorageTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("fbt-storage-").FullName;
    private readonly BrainIdentity id = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
    private readonly List<string> log = new();
    private static string Graph => Environment.GetEnvironmentVariable("FBT_GRAPH")!;

    public void Dispose() => Directory.Delete(root, recursive: true);

    private static void Wait(BrainLibrary.Binding brain)
    {
        Assert.True(SpinWait.SpinUntil(() =>
        {
            brain.Update(0);
            return !brain.Loading;
        }, 10000));
        Assert.False(brain.Blocked);
    }

    private void Drain(BrainLibrary library)
    {
        Assert.True(SpinWait.SpinUntil(() => !library.Pending(id), 10000));
        library.Poll();
    }

    private static byte[] Checkpoint(BrainBatch.Slot slot)
    {
        using var snapshot = slot.Snapshot(false);
        return snapshot.Capture();
    }

    private static byte[] Neural(BrainArchive archive, BrainIdentity id) => BrainEnvelope.Unpack(id.Seed, archive.Load()!.Value.State, out _).ToArray();

    private static Command Advance(BrainBatch batch, BrainBatch.Slot slot, int tick)
    {
        bool left = tick % 20 < 10;
        var cue = new CrewStimulus(left ? 1f : 0f, left ? 0f : 1f, tick % 4 == 0, new Experience(1, 1, 3, 0));
        slot.Observe(null, cue);
        batch.Submit(1);
        Assert.True(SpinWait.SpinUntil(() =>
        {
            batch.Poll();
            return slot.Latest?.UpdateIndex == batch.UpdateIndex - 1;
        }, 5000));
        return slot.Latest!.Value;
    }

    [Fact]
    public void RegionalKeysSurviveCampaignReloadAndRejectCollisions()
    {
        const string key = "station-88/saved-resident-12";
        var campaign = new object();
        var roster = new BrainRoster();
        var original = roster.Regional("server", campaign, key);
        Assert.False(roster.Expected(original));
        Assert.NotEqual(original, roster.Regional("server", campaign, key + "1"));
        Assert.Equal(original, roster.Regional("different", campaign, key));
        Assert.NotEqual(original, roster.Regional("server", new object(), key));
        Assert.Throws<InvalidDataException>(() => roster.Regional("server", campaign, " "));
        roster.Expect(original);
        XElement saved = new("session");
        roster.Campaign(campaign, saved, [], false);
        var returned = new BrainRoster();
        var restored = new object();
        returned.Campaign(restored, saved, [], true);
        Assert.Equal(original, returned.Regional("server", restored, key));
        Assert.True(returned.Expected(original));
        XElement copy = new(saved);
        var record = copy.Descendants("brain").Single();
        record.AddAfterSelf(new XElement(record));
        Assert.Throws<InvalidDataException>(() => returned.Campaign(restored, copy, [], true));
        saved.Descendants("brain").Single().SetAttributeValue("seed", original.Seed ^ 1);
        Assert.Throws<InvalidDataException>(() => returned.Campaign(restored, saved, [], true));
        Assert.Throws<InvalidDataException>(() => returned.Campaign(restored, saved, [], false));
        saved.Descendants("brain").Single().SetAttributeValue("seed", original.Seed);
        returned.Campaign(restored, saved, [], true);
        returned.Forget(original);
        returned.Campaign(restored, saved, [], false);
        Assert.Empty(saved.Descendants("brain"));
    }

    [Fact]
    public void ComponentEnvelopeBoundsAndValidatesBeforeInstall()
    {
        var envelope = new BrainEnvelope();
        var neural = new byte[] { 1, 2, 3 };
        Assert.Throws<InvalidDataException>(() => BrainEnvelope.Unpack(1, neural, out _));
        Assert.True(BrainEnvelope.Unpack(1, BrainEnvelope.Pack(1, neural, new()), out var none).SequenceEqual(neural));
        Assert.Empty(none);
        Assert.Throws<InvalidDataException>(() => envelope.Register("bad key", () => [], _ => () => { }));
        byte[] shared = [1, 2];
        envelope.Register("social", () => shared, _ => () => { });
        Assert.Throws<InvalidOperationException>(() => envelope.Register("social", () => [], _ => () => { }));
        var captured = envelope.Capture();
        shared[0] = 4;
        byte[] packed = BrainEnvelope.Pack(1, neural, captured);
        Assert.True(BrainEnvelope.Unpack(1, packed, out var parts).SequenceEqual(neural));
        Assert.Equal(new byte[] { 1, 2 }, parts["social"]);
        Assert.Throws<InvalidDataException>(() => BrainEnvelope.Unpack(2, packed, out _));
        Assert.Throws<InvalidDataException>(() => BrainEnvelope.Unpack(1, packed[..^1], out _));
        Assert.Throws<InvalidDataException>(() => BrainEnvelope.Unpack(1, packed.Concat(new byte[] { 2 }).ToArray(), out _));
        var plain = new BrainEnvelope();
        plain.Prepare(parts)();
        Assert.Equal(packed, BrainEnvelope.Pack(1, neural, plain.Capture()));
        packed[4] = 2;
        Assert.Contains("newer version", Assert.Throws<NotSupportedException>(() => BrainEnvelope.Unpack(1, packed, out _)).Message);
        envelope.Register("huge", () => new byte[256 * 1024 + 1], _ => () => { });
        Assert.Throws<InvalidDataException>(() => envelope.Capture());
        Assert.Throws<InvalidDataException>(() => BrainEnvelope.Pack(1, neural,
            Enumerable.Range(1, 5).ToDictionary(i => i.ToString(), _ => new byte[256 * 1024])));
        Assert.Throws<InvalidDataException>(() => BrainEnvelope.Pack(1, neural,
            Enumerable.Range(1, 17).ToDictionary(i => i.ToString(), _ => new byte[1])));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Data", "Graph")]
    public void SuspendOrArchiveMatchesTheNextHundredUninterruptedSlices(bool archive)
    {
        using var batch = BrainBatch.Load(Graph);
        using var library = new BrainLibrary(root, log.Add);
        using var original = batch.StartBrain(id.Seed);
        using var active = library.Attach(original, id, "Ana", 0);
        byte value = 42;
        active.Register("skills.v1", () => [value], bytes => () => value = bytes.Span[0]);
        Wait(active);
        for (int tick = 0; tick < 12; ++tick)
        {
            Advance(batch, original, tick);
        }
        byte[] before = Checkpoint(original);
        active.Suspend();
        if (archive)
        {
            library.Archive(id);
        }
        Drain(library);
        Assert.Equal(archive ? BrainState.Archived : BrainState.Suspended, library.State(id));
        Assert.Equal(1, library.Total);
        Assert.Equal(0, library.Loading);
        Assert.Equal(0, library.Count(BrainState.Active));
        Assert.Equal(archive, File.Exists(new BrainArchive(root, id).FileName(0, 1)));
        Assert.Throws<ObjectDisposedException>(() => active.Save());

        var expected = new Command[100];
        byte[] final;
        using (var control = batch.StartBrain(id.Seed))
        {
            for (int tick = 0; tick < 12; ++tick)
            {
                Advance(batch, control, tick);
            }
            Assert.True(before.AsSpan().SequenceEqual(Checkpoint(control)));
            for (int tick = 0; tick < expected.Length; ++tick)
            {
                expected[tick] = Advance(batch, control, tick);
            }
            final = Checkpoint(control);
            Advance(batch, control, 100);
            Advance(batch, control, 101);
        }

        if (archive)
        {
            library.Prefetch(id, expected: true);
            Drain(library);
            Assert.Equal(BrainState.Suspended, library.State(id));
        }

        value = 0;
        using var next = batch.StartBrain(id.Seed);
        using var restored = library.Attach(next, id, "Ana", batch.UpdateIndex, expected: true);
        restored.Register("skills.v1", () => [value], bytes => () => value = bytes.IsEmpty ? (byte)0 : bytes.Span[0]);
        Assert.Equal(1, library.Loading);
        Wait(restored);
        Assert.Equal(42, value);
        Assert.Equal(new RegionalCounts(1, 0, 0, 0, 0, 1), library.Counts);
        Assert.True(before.AsSpan().SequenceEqual(Checkpoint(next)));
        for (int tick = 0; tick < expected.Length; ++tick)
        {
            var actual = Advance(batch, next, tick);
            Assert.Equal(expected[tick].NeuralStep, actual.NeuralStep);
            Assert.Equal(expected[tick].SliceSpikes, actual.SliceSpikes);
            Assert.Equal(expected[tick].GiantFiberSpikes, actual.GiantFiberSpikes);
            Assert.Equal(expected[tick].Thrust, actual.Thrust);
            Assert.Equal(expected[tick].Turn, actual.Turn);
            Assert.Equal(expected[tick].Approach, actual.Approach);
            Assert.Equal(expected[tick].ActHz, actual.ActHz);
        }
        Assert.True(final.AsSpan().SequenceEqual(Checkpoint(next)));
        next.Reset();
        restored.ResetHistory();
        Assert.Equal(0, value);
        Assert.DoesNotContain(log, line => line.StartsWith("Could not", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Data", "Graph")]
    public void CampaignSaveKeepsSuspendedMemoryAndChecksTheFileBeforeEvicting()
    {
        using var batch = BrainBatch.Load(Graph);
        using var library = new BrainLibrary(root, log.Add);
        using var slot = batch.StartBrain(id.Seed);
        using var brain = library.Attach(slot, id, "Ana", 0);
        Wait(brain);
        Advance(batch, slot, 1);
        byte[] state = Checkpoint(slot);
        brain.Suspend();
        library.SaveSuspended();
        Drain(library);
        Assert.Equal(BrainState.Suspended, library.State(id));
        var archive = new BrainArchive(root, id);
        Assert.Equal(state, Neural(archive, id));
        string path = archive.FileName(0, 1);
        File.Move(path, path + ".backup");
        library.Archive(id);
        Drain(library);
        Assert.Equal(BrainState.Failed, library.State(id));
        File.Move(path + ".backup", path);
        library.Archive(id);
        Drain(library);
        Assert.Equal(BrainState.Archived, library.State(id));
        Assert.Equal(1, archive.Load()!.Value.Sequence);
    }

    [Fact]
    [Trait("Data", "Graph")]
    public void SavesWithoutAComponentStartItEmptyAndUnknownPartsAreKept()
    {
        using var batch = BrainBatch.Load(Graph);
        using var library = new BrainLibrary(root, log.Add);
        var archive = new BrainArchive(root, id);
        byte value = 123;
        using (var slot = batch.StartBrain(id.Seed))
        {
            archive.Save(BrainEnvelope.Pack(id.Seed, Checkpoint(slot), new()));
            using var brain = library.Attach(slot, id, "Ana", 0);
            brain.Register("visits", () => [value], bytes => () => value = bytes.IsEmpty ? (byte)0 : bytes.Span[0]);
            Wait(brain);
            Assert.Equal(0, value);
            Assert.Throws<InvalidOperationException>(() => brain.Register("late", () => [], _ => () => { }));
            value = 42;
        }

        Drain(library);
        using (var slot = batch.StartBrain(id.Seed))
        {
            using var brain = library.Attach(slot, id, "Ana", 0);
            Wait(brain);
            Advance(batch, slot, 1);
        }

        Drain(library);
        BrainEnvelope.Unpack(id.Seed, archive.Load()!.Value.State, out var parts);
        Assert.Equal(new byte[] { 42 }, parts["visits"]);
    }

    [Fact]
    [Trait("Data", "Graph")]
    public void AFailedLoadDoesNotBreakShutdown()
    {
        using var batch = BrainBatch.Load(Graph);
        var library = new BrainLibrary(root, log.Add);
        using var slot = batch.StartBrain(id.Seed);
        var brain = library.Attach(slot, id, "Ana", 0, expected: true);
        Assert.True(SpinWait.SpinUntil(() =>
        {
            brain.Update(0);
            return !brain.Loading;
        }, 5000));
        Assert.True(brain.Blocked);
        library.Dispose();
        Assert.Single(log, line => line.Contains("Expected saved state is missing"));
    }

    [Fact]
    [Trait("Data", "Graph")]
    public void ArchiveFailureRetainsTheOnlyCopyForRetry()
    {
        using var batch = BrainBatch.Load(Graph);
        using var library = new BrainLibrary(root, log.Add);
        using var slot = batch.StartBrain(id.Seed);
        using var brain = library.Attach(slot, id, "Ana", 0);
        Wait(brain);
        Advance(batch, slot, 1);
        var state = Checkpoint(slot);
        var path = Path.Combine(root, id.Server.ToString("N"));
        File.WriteAllText(path, "occupied");
        brain.Suspend();
        library.Archive(id);
        Drain(library);
        Assert.Equal(BrainState.Failed, library.State(id));
        Assert.Contains(log, line => line.Contains("retained in memory"));
        File.Move(path, path + ".old");
        library.Archive(id);
        Drain(library);
        Assert.Equal(BrainState.Archived, library.State(id));
        Assert.Equal(state, Neural(new BrainArchive(root, id), id));
    }

    [Fact]
    [Trait("Data", "Graph")]
    public void RemovalOutlivesSavesAndResurrectionAttempts()
    {
        using var batch = BrainBatch.Load(Graph);
        using var library = new BrainLibrary(root, log.Add);
        using var slot = batch.StartBrain(id.Seed);
        using var brain = library.Attach(slot, id, "Ana", 0);
        Wait(brain);
        brain.Save(export: true);
        brain.Save();
        Drain(library);
        var archive = new BrainArchive(root, id);
        Assert.True(File.Exists(archive.ExportPath));
        Advance(batch, slot, 1);
        brain.Save();
        library.Remove(id);
        library.Remove(id);
        Drain(library);
        Assert.Equal(0, library.Total);
        Assert.Equal(BrainState.Removed, library.State(id));
        Assert.Throws<ObjectDisposedException>(() => brain.Save());
        Assert.Throws<InvalidOperationException>(() => library.Attach(slot, id, "Ana", 0));
        Assert.False(File.Exists(archive.ExportPath));
        Assert.False(File.Exists(archive.FileName(0, 1)));
        Assert.Throws<InvalidDataException>(() => archive.Save(new byte[100]));
        using var restarted = new BrainLibrary(root, log.Add);
        restarted.Prefetch(id);
        Drain(restarted);
        Assert.Equal(BrainState.Failed, restarted.State(id));
    }

    [Fact]
    public void PrefetchRejectsMissingExpectedOrDamagedCurrentStateEvenWithAnOlderCopy()
    {
        var archive = new BrainArchive(root, id);
        archive.Save(new byte[80]);
        archive.Save(new byte[81], checkpoint: true);
        string file = archive.FileName(0, 2);
        byte[] state = File.ReadAllBytes(file);
        File.WriteAllBytes(file, state[..^3]);
        Assert.True(archive.Load()!.Value.Recovered);
        using var library = new BrainLibrary(root, log.Add);
        library.Prefetch(id, expected: true);
        Drain(library);
        Assert.Equal(BrainState.Failed, library.State(id));
        var other = id with { Character = Guid.NewGuid() };
        library.Prefetch(other, expected: true);
        Assert.True(SpinWait.SpinUntil(() => library.Loading == 0, 10000));
        Assert.Equal(2, library.Count(BrainState.Failed));
        var fresh = id with { Character = Guid.NewGuid() };
        library.Prefetch(fresh);
        library.Archive(fresh);
        Assert.True(SpinWait.SpinUntil(() => library.Loading == 0, 10000));
        Assert.Equal(BrainState.Unknown, library.State(fresh));
        Assert.Equal(2, library.Total);
    }
}
