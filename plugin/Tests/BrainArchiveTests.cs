using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Xml.Linq;
using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class BrainArchiveTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("fbt-memory-").FullName;
    private readonly BrainIdentity id = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Theory]
    [InlineData(BindingMode.Off)]
    [InlineData(BindingMode.Crew)]
    [InlineData(BindingMode.World)]
    public void CampaignPreservesAutoScope(BindingMode mode)
    {
        object prior = new();
        var roster = new BrainRoster();
        roster.SetAutomatic(prior, mode);
        var save = new XElement("campaign");
        roster.Campaign(prior, save, [], false);
        object next = new();
        var loaded = new BrainRoster();
        loaded.Campaign(next, save, [], true);
        Assert.Equal(mode, loaded.Automatic(next));
        Assert.Equal(BindingMode.Off, loaded.Automatic(new object()));

        loaded.SetAutomatic(next, BindingMode.Off);
        loaded.Campaign(next, save, [], false);
        Assert.Null(save.Attribute("flybrainworld"));
    }

    [Fact]
    public void CampaignRemembersExpectedStateAcrossReleaseAndRejectsBrokenIdentities()
    {
        var roster = new BrainRoster();
        var campaign = new object();
        var actor = new object();
        var saved = XElement.Parse("<session><bots><Character name='Ana'/></bots></session>");
        roster.Bind(actor, true);
        roster.Campaign(campaign, saved, [(actor, "Ana", false)], loading: false);
        roster.Bind(actor, false);
        roster.Campaign(campaign, saved, [(actor, "Ana", false)], loading: false);
        var other = new object();
        var loaded = new object();
        roster.Campaign(loaded, saved, [(other, "Ana", false)], loading: true);
        Assert.Equal(roster.Identify("server", campaign, actor), roster.Identify("server", loaded, other));
        Assert.False(roster.Bound(other));
        Assert.True(roster.Expected(other));
        var broken = new XElement(saved);
        broken.SetAttributeValue("flybraincampaign", "broken");
        Assert.Throws<InvalidDataException>(() => roster.Campaign(loaded, broken, [(other, "Ana", false)], loading: true));
        saved.Descendants("Character").Single().SetAttributeValue("flybrainid", "broken");
        Assert.Throws<InvalidDataException>(() => roster.Campaign(loaded, saved, [(other, "Ana", false)], loading: true));
    }

    [Fact]
    public void MissingCommittedCheckpointIsNotANewBrain()
    {
        var archive = new BrainArchive(root, id);
        archive.Save(new byte[150]);
        File.Move(archive.FileName(0, 1), Path.Combine(root, "interrupted"));
        Assert.Throws<InvalidDataException>(() => new BrainArchive(root, id).Load());
        string marker = Directory.GetFiles(root, "*.generation", SearchOption.AllDirectories).Single();
        File.WriteAllBytes(marker, File.ReadAllBytes(marker)[..2]);
        Assert.Throws<InvalidDataException>(() => new BrainArchive(root, id).Load());
        archive.Reset();
        Assert.Null(archive.Load());
    }

    [Fact]
    public void SavingOverOnlyDamagedCheckpointsWritesAFullOne()
    {
        var archive = new BrainArchive(root, id);
        byte[] state = new byte[2000];
        new Random(31).NextBytes(state);
        archive.Save(state);
        string damaged = archive.FileName(0, 1);
        File.WriteAllBytes(damaged, File.ReadAllBytes(damaged)[..^7]);
        Assert.Throws<InvalidDataException>(() => archive.Load());

        var saved = archive.Save(state);
        Assert.Equal(2, saved.Sequence);
        Assert.Equal(0, saved.Basis);
        Assert.True(state.AsSpan().SequenceEqual(new BrainArchive(root, id).Load(exact: true)!.Value.State));
    }

    [Fact]
    public void ExactLoadTakesACheckpointPublishedJustBeforeItsMarker()
    {
        var archive = new BrainArchive(root, id);
        archive.Save([4, 8, 15]);
        string marker = Directory.GetFiles(root, "*.generation", SearchOption.AllDirectories).Single();
        byte[] stale = File.ReadAllBytes(marker);
        archive.Save([16, 23, 42]);
        byte[] current = File.ReadAllBytes(marker);

        File.WriteAllBytes(marker, stale);
        Assert.Equal(new byte[] { 16, 23, 42 }, archive.Load(exact: true)!.Value.State);

        File.WriteAllBytes(marker, current);
        File.Delete(archive.FileName(0, 2));
        Assert.Throws<InvalidDataException>(() => archive.Load(exact: true));
    }

    [Fact]
    public void UsesCompressedDeltasAndRecoversFromDamageWithoutCrossingTheResetBoundary()
    {
        var archive = new BrainArchive(root, id);
        Assert.Null(archive.Load());
        byte[] first = new byte[100000];
        new Random(204).NextBytes(first);
        var full = archive.Save(first);
        Assert.Equal(0, full.Basis);
        byte[] next = first.ToArray();
        next[150] ^= 23;
        var change = archive.Save(next);
        Assert.Equal(full.Sequence, change.Basis);
        Assert.True(change.Bytes < 1024);
        Assert.True(next.AsSpan().SequenceEqual(new BrainArchive(root, id).Load()!.Value.State));
        var saved = File.ReadAllBytes(archive.FileName(0, change.Sequence));
        File.WriteAllBytes(archive.FileName(0, change.Sequence), saved[..^7]);
        var previous = archive.Load()!.Value;
        Assert.True(previous.Recovered);
        Assert.True(first.AsSpan().SequenceEqual(previous.State));
        archive.Save(next, export: true);
        Assert.True(next.AsSpan().SequenceEqual(archive.Load(import: true)!.Value.State));
        archive.Reset();
        Assert.Null(archive.Load());
        Assert.False(File.Exists(archive.ExportPath));
        File.WriteAllBytes(archive.FileName(0, change.Sequence), saved);
        Assert.Null(new BrainArchive(root, id).Load());
        archive.Reset();
        Assert.Null(new BrainArchive(root, id).Load());
        archive.Save(first);
        Assert.True(File.Exists(archive.FileName(2, 1)));
    }

    [Fact]
    public void RejectsCrossCharacterCrossServerAndCrossCampaignImportsAndCorruptHeaders()
    {
        var archive = new BrainArchive(root, id);
        archive.Save(new byte[128], export: true);
        foreach (var foreign in new[] { id with { Server = Guid.NewGuid() }, id with { Campaign = Guid.NewGuid() }, id with { Character = Guid.NewGuid() } })
        {
            Assert.NotEqual(foreign.Seed, id.Seed);
            var other = new BrainArchive(root, foreign);
            Assert.Null(other.Load());
            Directory.CreateDirectory(Path.GetDirectoryName(other.ExportPath)!);
            File.Copy(archive.ExportPath, other.ExportPath);
            Assert.Throws<InvalidDataException>(() => other.Load(import: true));
        }

        byte[] original = File.ReadAllBytes(archive.ExportPath);
        foreach (int offset in new[] { 7, 32, 55, 56, 64, 72, 80, 88, 117 })
        {
            var corrupt = original.ToArray();
            corrupt[offset] ^= 133;
            File.WriteAllBytes(archive.ExportPath, corrupt);
            Assert.Throws<InvalidDataException>(() => archive.Load(import: true));
        }

        BinaryPrimitives.WriteInt32LittleEndian(original.AsSpan(80), int.MaxValue);
        File.WriteAllBytes(archive.ExportPath, original);
        Assert.Throws<InvalidDataException>(() => archive.Load(import: true));
    }

    [Theory]
    [InlineData(7, 1)]
    [InlineData(2, 3)]
    public void SavesAndExportsAreIsolatedByAbiAndMemoryVersion(uint abi, uint format)
    {
        var archive = new BrainArchive(root, id);
        var foreign = new BrainArchive(root, id, new MemoryKey(abi, format));
        var saved = archive.Save([4, 8, 15]);
        Assert.Equal(MemoryKey.Release, saved.Producer);
        Assert.Contains(Path.Combine("abi-2", "memory-v1"), archive.ExportPath);
        Assert.NotEqual(archive.ExportPath, foreign.ExportPath);
        Assert.Null(foreign.Load());

        archive.Save([16, 23, 42], export: true);
        Directory.CreateDirectory(Path.GetDirectoryName(foreign.ExportPath)!);
        File.Copy(archive.ExportPath, foreign.ExportPath);
        Assert.Throws<InvalidDataException>(() => foreign.Load(import: true));

        foreign.Save([9, 3]);
        foreign.Save([33], export: true);
        archive.Reset();
        Assert.Equal(new byte[] { 9, 3 }, foreign.Load()!.Value.State);
        Assert.Equal(new byte[] { 33 }, foreign.Load(import: true)!.Value.State);

        string path = archive.FileName(1, 1);
        File.Copy(foreign.FileName(0, 1), path);
        Assert.Throws<InvalidDataException>(() => archive.Load());
    }

    [Theory]
    [InlineData("FBTMEM01")]
    [InlineData("FBTMEM02")]
    public void EarlierFullOnlyArchivesMigrateAndRotate(string signature)
    {
        var archive = new BrainArchive(root, id);
        byte[] state = new byte[2000];
        new Random(8).NextBytes(state);
        var old = new BrainArchive(Path.Combine(root, "source"), id);
        old.Save(state);
        byte[] entry = File.ReadAllBytes(old.FileName(0, 1));
        byte[] header = entry[..84];
        System.Text.Encoding.ASCII.GetBytes(signature).CopyTo(header, 0);
        byte[] checksum = System.Security.Cryptography.SHA256.HashData(header.Concat(state).ToArray());
        string campaign = Path.Combine(root, id.Server.ToString("N"), id.Campaign.ToString("N"));
        string directory = Path.Combine(campaign, id.Character.ToString("N"));
        string file = Path.Combine(directory, 0.ToString("D18"), 1.ToString("D18") + ".fbt");
        BrainArchive.Publish(file, header, checksum, entry.AsSpan(132));
        File.WriteAllBytes(directory + ".generation", new byte[8]);
        Assert.Null(new BrainArchive(root, id, new MemoryKey(3, 1)).Load());
        Assert.Null(new BrainArchive(root, id, new MemoryKey(2, 2)).Load());
        Assert.True(state.AsSpan().SequenceEqual(archive.Load()!.Value.State));
        Assert.Equal(1, archive.Save(state).Sequence);
        for (int i = 2; i < 30; ++i)
        {
            state[i] = 0;
            var saved = archive.Save(state);
            Assert.True(state.AsSpan().SequenceEqual(saved.State));
            if (i % 6 == 1)
            {
                Assert.Equal(0, saved.Basis);
            }
        }

        string folder = Path.GetDirectoryName(archive.FileName(0, 1))!;
        Assert.True(Directory.GetFiles(folder, "*.fbt").Length <= 14);
        Assert.Equal(MemoryKey.Release, archive.Load()!.Value.Producer);

        archive.Reset();
        Assert.False(File.Exists(file));
        Assert.False(File.Exists(directory + ".generation"));
        BrainArchive.Publish(file, header, checksum, entry.AsSpan(132));
        Assert.Null(new BrainArchive(root, id).Load());
    }

    private static void Wait(BrainLibrary.Binding binding, Action? restored = null)
    {
        Assert.True(SpinWait.SpinUntil(() =>
        {
            if (binding.Update(0))
            {
                restored?.Invoke();
            }

            return !binding.Loading;
        }, 10000));
        Assert.False(binding.Blocked);
    }

    private static void Advance(BrainBatch batch, BrainBatch.Slot slot, Experience experience)
    {
        slot.Observe(null, new CrewStimulus(0.8f, 0.6f, true, experience));
        batch.Submit(1);
        Assert.True(SpinWait.SpinUntil(() =>
        {
            batch.Poll();
            return slot.Latest != null;
        }, 5000));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Data", "Graph")]
    public void FailedManualReadKeepsLiveMemoryAndQueuedSaves(bool import)
    {
        using var batch = BrainBatch.Load(Environment.GetEnvironmentVariable("FBT_GRAPH")!);
        using var slot = batch.StartBrain(id.Seed);
        var log = new List<string>();
        using var writer = new BrainLibrary(root, log.Add);
        using var brain = writer.Attach(slot, id, "Ana", 0);
        Wait(brain);
        Advance(batch, slot, new Experience(1, 1, 3, 0));
        Assert.DoesNotContain("pristine", brain.Report());
        using var capture = slot.Snapshot(false);
        byte[] live = capture.Capture();
        brain.Load(import);
        brain.Save();
        Wait(brain);
        writer.Dispose();
        Assert.Contains(log, line => line.Contains("Live memory retained"));
        Assert.True(live.AsSpan().SequenceEqual(new BrainArchive(root, id).Load()!.Value.State));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Data", "Graph")]
    public void StartupRefusesMissingOrCorruptExpectedStateUntilReset(bool corrupt)
    {
        var archive = new BrainArchive(root, id);
        if (corrupt)
        {
            archive.Save(new byte[100]);
        }

        using var batch = BrainBatch.Load(Environment.GetEnvironmentVariable("FBT_GRAPH")!);
        using var slot = batch.StartBrain(id.Seed);
        var log = new List<string>();
        using var writer = new BrainLibrary(root, log.Add);
        using var brain = writer.Attach(slot, id, "Ana", 0, expected: true);
        brain.Save();
        Assert.True(SpinWait.SpinUntil(() =>
        {
            brain.Update(0);
            return !brain.Loading;
        }, 10000));
        Assert.True(brain.Blocked);
        Assert.Throws<InvalidOperationException>(() => brain.Save());
        brain.Save(automatic: true);
        slot.Reset();
        brain.ResetHistory();
        Assert.False(brain.Blocked);
        brain.Save();
        writer.Dispose();
        Assert.Contains(log, line => line.Contains("Could not restore"));
        Assert.Contains(log, line => line.Contains("persisted memory cleared"));
        Assert.False(File.Exists(archive.FileName(0, 1)));
        Assert.True(File.Exists(archive.FileName(1, 1)));
    }

    [Fact]
    [Trait("Data", "Graph")]
    public void ClosingDuringFailedStartupNeverReplacesTheDamagedCheckpoint()
    {
        var archive = new BrainArchive(root, id);
        archive.Save(new byte[100]);
        using var batch = BrainBatch.Load(Environment.GetEnvironmentVariable("FBT_GRAPH")!);
        using var slot = batch.StartBrain(id.Seed);
        var log = new List<string>();
        using var writer = new BrainLibrary(root, log.Add);
        using var pending = writer.Attach(slot, id, "Ana", 0);
        pending.Save();
        writer.Dispose();
        Assert.Contains(log, line => line.Contains("Could not restore"));
        Assert.Equal(1, archive.Load()!.Value.Sequence);
        Assert.False(File.Exists(archive.FileName(0, 2)));
    }

    [Fact]
    [Trait("Data", "Graph")]
    public void ImmediateRebindAndExitDrainUseTheVerifiedCheckpoint()
    {
        using var batch = BrainBatch.Load(Environment.GetEnvironmentVariable("FBT_GRAPH")!);
        var log = new List<string>();
        using var writer = new BrainLibrary(root, log.Add);
        byte[] live;
        using (var slot = batch.StartBrain(id.Seed))
        {
            using var brain = writer.Attach(slot, id, "Ana", 0);
            Wait(brain);
            Advance(batch, slot, new Experience(1, 1, 3, 0));
            using var capture = slot.Snapshot(false);
            live = capture.Capture();
            brain.Save();
        }

        using var next = batch.StartBrain(id.Seed);
        using var pending = writer.Attach(next, id, "Ana", 1, expected: true);
        Assert.Throws<InvalidOperationException>(() => writer.Attach(next, id, "Ana", 1));
        pending.Save();
        pending.Save(export: true);
        writer.Dispose();
        Assert.Throws<ObjectDisposedException>(() => writer.Attach(next, id, "Ana", 1));
        Assert.DoesNotContain(log, line => line.StartsWith("Could not", StringComparison.Ordinal));
        var archive = new BrainArchive(root, id);
        Assert.True(live.AsSpan().SequenceEqual(archive.Load()!.Value.State));
        Assert.True(live.AsSpan().SequenceEqual(archive.Load(import: true)!.Value.State));
    }

    [Fact]
    [Trait("Data", "Graph")]
    public void CheckpointSurvivesReleaseRestartImportAndConcurrentReset()
    {
        string graph = Environment.GetEnvironmentVariable("FBT_GRAPH")!;
        var log = new List<string>();
        byte[] snapshot;
        var sibling = id with { Character = Guid.NewGuid() };
        using (var writer = new BrainLibrary(root, log.Add))
        using (var batch = BrainBatch.Load(graph))
        {
            using var slot = batch.StartBrain(id.Seed);
            using var first = writer.Attach(slot, id, "first", 0);
            Wait(first);
            for (int j = 0; j < 15; ++j)
            {
                Advance(batch, slot, new Experience(1, 1, 3, 0));
            }

            Assert.True(slot.Memory.Modified > 0);
            Assert.True(slot.Memory.Pairings > 0);
            using var capture = slot.Snapshot(false);
            snapshot = capture.Capture();
            first.Save(export: true);
            first.Save();
        }

        using (var writer = new BrainLibrary(root, log.Add))
        using (var batch = BrainBatch.Load(graph))
        {
            using var slot = batch.StartBrain(id.Seed);
            using var other = batch.StartBrain(sibling.Seed);
            using var first = writer.Attach(slot, id, "first", 0);
            using var second = writer.Attach(other, sibling, "second", 0);
            bool loaded = false;
            Wait(first, () => loaded = true);
            Wait(second);
            Assert.True(loaded);
            using var capture = slot.Snapshot(false);
            Assert.True(snapshot.AsSpan().SequenceEqual(capture.Capture()));
            Assert.Equal(0u, other.Memory.Modified);
            batch.Learning = false;
            ulong pairs = slot.Memory.Pairings;
            Advance(batch, slot, new Experience(3, 2, 3, 0));
            Assert.Equal(pairs, slot.Memory.Pairings);
            batch.Learning = true;
            Advance(batch, other, new Experience(2, 1, 0, 3));
            Assert.True(other.Memory.Modified > 0);
            first.Load(import: true);
            Wait(first);
            using var imported = slot.Snapshot(false);
            Assert.True(snapshot.AsSpan().SequenceEqual(imported.Capture()));
            Assert.Null(slot.Latest);
            for (int k = 0; k < 4; ++k)
            {
                first.Save();
            }

            second.Save();
            first.Load();
            slot.Reset();
            first.ResetHistory();
            Assert.Equal(0u, slot.Memory.Modified);
            Assert.True(other.Memory.Modified > 0);
        }

        using (var writer = new BrainLibrary(root, log.Add))
        using (var batch = BrainBatch.Load(graph))
        {
            using var slot = batch.StartBrain(id.Seed);
            using var other = batch.StartBrain(sibling.Seed);
            using var first = writer.Attach(slot, id, "first", 0);
            using var second = writer.Attach(other, sibling, "second", 0);
            Wait(first);
            Wait(second);
            using var capture = slot.Snapshot(false);
            using var neighbor = other.Snapshot(false);
            _ = capture.Capture();
            _ = neighbor.Capture();
            Assert.Equal(0u, slot.Memory.Modified);
            Assert.True(other.Memory.Modified > 0);
            Assert.False(File.Exists(new BrainArchive(root, id).ExportPath));
        }

        Assert.DoesNotContain(log, line => line.StartsWith("Could not", StringComparison.Ordinal));
    }
}
