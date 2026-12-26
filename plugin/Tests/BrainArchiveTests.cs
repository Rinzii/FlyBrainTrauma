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
        Assert.Equal(BindingMode.Crew, loaded.Automatic(new object()));

        loaded.SetAutomatic(next, BindingMode.Off);
        loaded.Campaign(next, save, [], false);
        Assert.Null(save.Attribute("flybrainworld"));
    }

    [Fact]
    public void ACampaignFollowsTheSettingUntilSomeoneDecidesForIt()
    {
        var setting = BindingMode.Crew;
        var roster = new BrainRoster { Fallback = () => setting };
        object campaign = new();
        var save = new XElement("campaign");
        roster.Campaign(campaign, save, [], loading: false);
        Assert.Null(save.Attribute("flybrainauto"));

        object loaded = new();
        roster.Campaign(loaded, save, [], loading: true);
        Assert.Equal(BindingMode.Crew, roster.Automatic(loaded));
        setting = BindingMode.Off;
        Assert.Equal(BindingMode.Off, roster.Automatic(loaded));

        roster.SetAutomatic(loaded, BindingMode.Crew);
        roster.Campaign(loaded, save, [], loading: false);
        object decided = new();
        roster.Campaign(decided, save, [], loading: true);
        Assert.Equal(BindingMode.Crew, roster.Automatic(decided));

        roster.SetAutomatic(decided, null);
        roster.Campaign(decided, save, [], loading: false);
        Assert.Equal(BindingMode.Off, roster.Automatic(decided));
        Assert.Null(save.Attribute("flybrainauto"));
    }

    [Fact]
    public void AReleasedFlyStaysReleasedAfterALoad()
    {
        var roster = new BrainRoster();
        object campaign = new(), released = new(), hired = new();
        var save = XElement.Parse("<session><bots><Character name='Ana'/><Character name='Ben'/></bots></session>");
        roster.Bind(released, true);
        roster.Bind(released, false);
        roster.Campaign(campaign, save, [(released, "Ana", false), (hired, "Ben", false)], loading: false);

        object next = new(), ana = new(), ben = new();
        var loaded = new BrainRoster();
        loaded.Campaign(next, save, [(ana, "Ana", false), (ben, "Ben", false)], loading: true);
        Assert.True(loaded.Released(ana));
        Assert.False(loaded.Released(ben));
        loaded.Bind(ana, true);
        Assert.False(loaded.Released(ana));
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
    public void AFailedSaveLeavesNothingBehind()
    {
        string path = Path.Combine(root, "brain.fbt");
        Directory.CreateDirectory(path);
        Assert.ThrowsAny<Exception>(() => BrainArchive.Publish(path, [1], [2], [3]));
        Assert.Empty(Directory.GetFiles(root));
    }

    [Fact]
    public void SinglePlayerSavesKeepEachCrewMembersBrain()
    {
        var campaign = new object();
        var ana = new object();
        var ben = new object();
        var saved = XElement.Parse("<singleplayercampaign><crew><Character name='Ana'/><Character name='Ben'/><activeorders/></crew></singleplayercampaign>");
        var roster = new BrainRoster();
        roster.SetAutomatic(campaign, BindingMode.Crew);
        roster.Bind(ana, true);
        roster.Campaign(campaign, saved, [(ana, "Ana", false), (ben, "Ben", false)], loading: false);

        var next = new object();
        var nextAna = new object();
        var nextBen = new object();
        var loaded = new BrainRoster();
        loaded.Campaign(next, saved, [(nextAna, "Ana", false), (nextBen, "Ben", false)], loading: true);
        Assert.Equal(BindingMode.Crew, loaded.Automatic(next));
        Assert.True(loaded.Bound(nextAna));
        Assert.False(loaded.Bound(nextBen));
        Assert.Equal(roster.Identify("game", campaign, ana), loaded.Identify("game", next, nextAna));
        Assert.Equal(roster.Identify("game", campaign, ben), loaded.Identify("game", next, nextBen));

        Assert.Throws<InvalidDataException>(() => loaded.Campaign(next, saved, [(nextAna, "Ana", false)], loading: true));
        Assert.True(loaded.Blocked(next));
    }

    [Fact]
    public void MultiplayerSavesUseTheirBotsEvenWithACrewList()
    {
        var campaign = new object();
        var ana = new object();
        var saved = XElement.Parse("<multiplayercampaign><crew><Character name='Ben'/></crew><bots><Character name='Ana'/></bots></multiplayercampaign>");
        var roster = new BrainRoster();
        roster.Campaign(campaign, saved, [(ana, "Ana", false)], loading: false);
        Assert.NotNull(saved.Element("bots")!.Element("Character")!.Attribute("flybrainid"));
        Assert.Null(saved.Element("crew")!.Element("Character")!.Attribute("flybrainid"));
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
        foreach (int offset in new[] { 7, 12, 17, 24, 71, 72, 80, 88, 117 })
        {
            var corrupt = original.ToArray();
            corrupt[offset] ^= 133;
            File.WriteAllBytes(archive.ExportPath, corrupt);
            Assert.Throws<InvalidDataException>(() => archive.Load(import: true));
        }

        BinaryPrimitives.WriteInt32LittleEndian(original.AsSpan(12), int.MaxValue);
        File.WriteAllBytes(archive.ExportPath, original);
        Assert.Throws<InvalidDataException>(() => archive.Load(import: true));
    }

    [Fact]
    public void ReadsItsOwnFormatAndOlderOnesAndLeavesNewerOnesAlone()
    {
        var archive = new BrainArchive(root, id);
        var newer = new BrainArchive(root, id, AbiCheck.ExpectedMemoryVersion + 1);
        Assert.Equal(BrainArchive.Release, archive.Save([4, 8, 15]).Producer);
        Assert.Equal(new byte[] { 4, 8, 15 }, newer.Load(exact: true)!.Value.State);

        newer.Save([16, 23, 42]);
        newer.Save([7], export: true);
        string file = archive.FileName(0, 2);
        byte[] written = File.ReadAllBytes(file);
        Assert.Contains("newer version", Assert.Throws<NotSupportedException>(() => archive.Load()).Message);
        Assert.Throws<NotSupportedException>(() => archive.Load(import: true));
        Assert.Throws<NotSupportedException>(() => archive.Save([1]));
        Assert.Equal(written, File.ReadAllBytes(file));
        Assert.False(File.Exists(archive.FileName(0, 3)));
    }

    [Fact]
    public void FilesFromEarlierBuildsAreIgnoredAndLeftAlone()
    {
        string campaign = Path.Combine(root, id.Server.ToString("N"), id.Campaign.ToString("N"));
        string character = id.Character.ToString("N");
        string[] old = new[] { campaign, Path.Combine(campaign, "abi-2", "memory-v1"), Path.Combine(campaign, "abi-3", "memory-v1") }
            .SelectMany(folder => new[]
            {
                Path.Combine(folder, character, 0.ToString("D18"), 1.ToString("D18") + ".fbt"),
                Path.Combine(folder, character + ".generation"),
                Path.Combine(folder, "exports", character + ".fbt")
            }).ToArray();
        foreach (string file in old)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "FBTMEM03 " + file);
        }

        var archive = new BrainArchive(root, id);
        Assert.Null(archive.Load(exact: true));
        Assert.Throws<InvalidDataException>(() => archive.Load(import: true));
        archive.Save([4, 8, 15]);
        archive.Reset();
        archive.Remove();
        Assert.All(old, file => Assert.Equal("FBTMEM03 " + file, File.ReadAllText(file)));
    }

    [Fact]
    public void CampaignsFromEarlierBuildsKeepTheirCrewButExpectNoSaves()
    {
        var roster = new BrainRoster();
        var campaign = new object();
        var actor = new object();
        var saved = XElement.Parse("<session><bots><Character name='Ana'/></bots></session>");
        roster.Bind(actor, true);
        roster.Campaign(campaign, saved, [(actor, "Ana", false)], loading: false);

        var newer = new XElement(saved);
        newer.SetAttributeValue("flybrainformat", 2);
        var refused = new object();
        Assert.Contains("newer version", Assert.Throws<NotSupportedException>(
            () => new BrainRoster().Campaign(refused, newer, [(new object(), "Ana", false)], loading: true)).Message);
        Assert.True(roster.Blocked(refused));

        saved.SetAttributeValue("flybrainformat", null);
        var next = new object();
        var loaded = new BrainRoster();
        loaded.Campaign(new object(), saved, [(next, "Ana", false)], loading: true);
        Assert.True(loaded.Bound(next));
        Assert.False(loaded.Expected(next));
    }

    private static byte[] Neural(ArchiveEntry? entry, BrainIdentity id) => BrainEnvelope.Unpack(id.Seed, entry!.Value.State, out _).ToArray();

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
        Assert.Equal(live, Neural(new BrainArchive(root, id).Load(), id));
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
        Assert.Equal(live, Neural(archive.Load(), id));
        Assert.Equal(live, Neural(archive.Load(import: true), id));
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
