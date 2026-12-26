using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;

namespace FlyBrainTrauma;

public readonly record struct BrainIdentity(Guid Server, Guid Campaign, Guid Character)
{
    public ulong Seed
    {
        get
        {
            Span<byte> bytes = stackalloc byte[48];
            Write(bytes);

            return BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(bytes));
        }
    }

    internal void Write(Span<byte> bytes)
    {
        Server.TryWriteBytes(bytes);
        Campaign.TryWriteBytes(bytes[16..]);
        Character.TryWriteBytes(bytes[32..]);
    }
}

internal readonly record struct ArchiveEntry(byte[] State, long Sequence, long Basis, int Bytes, Version Producer, bool Recovered = false);

internal sealed class BrainArchive
{
    private const int Maximum = 32 * 1024 * 1024;
    private const int Header = 96;
    private const int Digest = 32;
    private const int CheckpointEvery = 6;
    private static ReadOnlySpan<byte> Magic => "FBTBRAIN"u8;
    internal static readonly Version Release = typeof(BrainArchive).Assembly.GetName().Version!;
    private readonly BrainIdentity id;
    private readonly uint format;
    private readonly string directory;
    private readonly string committed;
    private readonly string removed;
    internal string ExportPath { get; }

    internal BrainArchive(string root, BrainIdentity id, uint format = AbiCheck.ExpectedMemoryVersion)
    {
        this.id = id;
        this.format = format;
        string saves = Path.Combine(root, id.Server.ToString("N"), id.Campaign.ToString("N"), "saves");
        directory = Path.Combine(saves, id.Character.ToString("N"));
        committed = directory + ".generation";
        removed = directory + ".removed";
        ExportPath = Path.Combine(saves, "exports", id.Character.ToString("N") + ".fbt");
    }

    private static string Number(long number) => number.ToString("D18", CultureInfo.InvariantCulture);
    private string Generation(long epoch) => Path.Combine(directory, Number(epoch));
    internal string FileName(long epoch, long sequence) => Path.Combine(Generation(epoch), Number(sequence) + ".fbt");

    private static IEnumerable<long> Numbers(IEnumerable<string> paths)
    {
        foreach (string path in paths)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            if (long.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out long n) && name == Number(n))
            {
                yield return n;
            }
        }
    }

    private long Epoch => Directory.Exists(directory)
        ? Numbers(Directory.EnumerateDirectories(directory)).DefaultIfEmpty().Max()
        : 0;

    private long[] Sequences(long epoch) => Directory.Exists(Generation(epoch))
        ? Numbers(Directory.EnumerateFiles(Generation(epoch), "*.fbt")).OrderDescending().ToArray()
        : Array.Empty<long>();

    private static byte[] Compress(ReadOnlySpan<byte> state)
    {
        using var stream = new MemoryStream();
        using (var encoder = new BrotliStream(stream, CompressionLevel.Fastest, leaveOpen: true))
        {
            encoder.Write(state);
        }

        return stream.ToArray();
    }

    private static void Difference(Span<byte> state, ReadOnlySpan<byte> basis)
    {
        int count = Math.Min(state.Length, basis.Length);
        for (int i = 0; i < count; ++i)
        {
            state[i] ^= basis[i];
        }
    }

    private static byte[] Checksum(ReadOnlySpan<byte> header, ReadOnlySpan<byte> state)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(header);
        hash.AppendData(state);

        return hash.GetHashAndReset();
    }

    internal static void Publish(string path, ReadOnlySpan<byte> header, ReadOnlySpan<byte> digest, ReadOnlySpan<byte> compressed)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string stage = path + "." + Guid.NewGuid().ToString("N") + ".pending";
        try
        {
            using (var file = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(header);
                file.Write(digest);
                file.Write(compressed);
                file.Flush(flushToDisk: true);
            }

            File.Move(stage, path, overwrite: true);
        }
        catch
        {
            File.Delete(stage);
            throw;
        }
    }

    internal ArchiveEntry Save(byte[] state, bool export = false, bool checkpoint = false)
    {
        EnsureAlive();
        if (state.Length == 0 || state.Length > Maximum)
        {
            throw new InvalidDataException("Invalid neural state length");
        }

        long epoch = Epoch;
        long[] sequences = Sequences(epoch);
        long sequence = export ? 0 : checked(sequences.FirstOrDefault() + 1);
        long basis = 0;
        byte[] compressed = Compress(state);
        if (!export && !checkpoint && sequences.Length > 0 && (sequence - 1) % CheckpointEvery != 0)
        {
            if (TryLatest(epoch, sequences) is { Recovered: false } latest)
            {
                // Use the last full save so we only need two files to restore a delta.
                long reference = latest.Basis == 0 ? latest.Sequence : latest.Basis;
                byte[] baseline = latest.Basis == 0 ? latest.State : Read(FileName(epoch, reference), epoch, reference, true).State;
                byte[] change = state.AsSpan().ToArray();
                Difference(change, baseline);
                byte[] delta = Compress(change);
                if (delta.Length < compressed.Length)
                {
                    compressed = delta;
                    basis = reference;
                }
            }
        }

        Span<byte> header = stackalloc byte[Header];
        Magic.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[8..], format);
        BinaryPrimitives.WriteInt32LittleEndian(header[12..], state.Length);
        WriteRelease(header[16..]);
        id.Write(header[24..]);
        BinaryPrimitives.WriteInt64LittleEndian(header[72..], epoch);
        BinaryPrimitives.WriteInt64LittleEndian(header[80..], sequence);
        BinaryPrimitives.WriteInt64LittleEndian(header[88..], basis);
        string path = export ? ExportPath : FileName(epoch, sequence);
        Publish(path, header, Checksum(header, state), compressed);
        var saved = Read(path, epoch, sequence, export);
        if (!export)
        {
            Span<byte> generation = stackalloc byte[24];
            BinaryPrimitives.WriteInt64LittleEndian(generation, epoch);
            BinaryPrimitives.WriteInt64LittleEndian(generation[8..], sequence);
            BinaryPrimitives.WriteUInt64LittleEndian(generation[16..], id.Seed);
            Publish(committed, generation, default, default);
            Trim(epoch, sequences, basis);
        }

        return saved;
    }

    private static void WriteRelease(Span<byte> bytes)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, checked((ushort)Release.Major));
        BinaryPrimitives.WriteUInt16LittleEndian(bytes[2..], checked((ushort)Release.Minor));
        BinaryPrimitives.WriteUInt16LittleEndian(bytes[4..], checked((ushort)Release.Build));
        BinaryPrimitives.WriteUInt16LittleEndian(bytes[6..], checked((ushort)Release.Revision));
    }

    private static Version ReadRelease(ReadOnlySpan<byte> bytes) =>
        new(BinaryPrimitives.ReadUInt16LittleEndian(bytes), BinaryPrimitives.ReadUInt16LittleEndian(bytes[2..]),
            BinaryPrimitives.ReadUInt16LittleEndian(bytes[4..]), BinaryPrimitives.ReadUInt16LittleEndian(bytes[6..]));

    private void Trim(long epoch, long[] sequences, long basis)
    {
        var keep = new HashSet<long> { basis };
        int full = 0;
        foreach (long sequence in sequences)
        {
            if (full < 2)
            {
                try
                {
                    var entry = Read(FileName(epoch, sequence), epoch, sequence, false);
                    keep.Add(sequence);
                    if (entry.Basis == 0)
                    {
                        ++full;
                    }
                }
                catch (InvalidDataException)
                {
                    continue;
                }
            }

            if (!keep.Contains(sequence))
            {
                File.Delete(FileName(epoch, sequence));
            }
        }
    }

    internal ArchiveEntry? Load(bool import = false, bool exact = false)
    {
        EnsureAlive();
        long epoch = Epoch;
        if (import)
        {
            return Read(ExportPath, epoch, 0, true);
        }

        long[] sequences = Sequences(epoch);
        if (File.Exists(committed))
        {
            using var marker = File.OpenRead(committed);
            Span<byte> bytes = stackalloc byte[24];
            if (marker.Length != bytes.Length)
            {
                throw new InvalidDataException("Damaged checkpoint generation");
            }

            marker.ReadExactly(bytes);
            long generation = BinaryPrimitives.ReadInt64LittleEndian(bytes);
            if (generation != epoch || sequences.Length == 0 || BinaryPrimitives.ReadUInt64LittleEndian(bytes[16..]) != id.Seed ||
                exact && BinaryPrimitives.ReadInt64LittleEndian(bytes[8..]) > sequences[0])
            {
                throw new InvalidDataException("Expected checkpoint generation is missing");
            }
        }

        if (sequences.Length == 0)
        {
            return null;
        }

        return exact ? Read(FileName(epoch, sequences[0]), epoch, sequences[0], false) : Latest(epoch, sequences);
    }

    private ArchiveEntry Latest(long epoch, long[] sequences) =>
        TryLatest(epoch, sequences) ?? throw new InvalidDataException("No intact checkpoint in this brain's current generation");

    private ArchiveEntry? TryLatest(long epoch, long[] sequences)
    {
        foreach (long sequence in sequences)
        {
            try
            {
                return Read(FileName(epoch, sequence), epoch, sequence, false) with { Recovered = sequence != sequences[0] };
            }
            catch (InvalidDataException)
            {
                continue;
            }
        }

        return null;
    }

    private ArchiveEntry Read(string path, long epoch, long sequence, bool full)
    {
        if (!File.Exists(path))
        {
            throw new InvalidDataException("Checkpoint file missing");
        }

        using var file = File.OpenRead(path);
        if (file.Length <= Header + Digest || file.Length > Maximum * 2)
        {
            throw new InvalidDataException("Invalid checkpoint length");
        }

        Span<byte> header = stackalloc byte[Header];
        file.ReadExactly(header);
        if (!header.StartsWith(Magic))
        {
            throw new InvalidDataException("Not a saved fly brain");
        }

        Version producer = ReadRelease(header[16..]);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header[8..]) > format)
        {
            throw new NotSupportedException($"A newer version of FlyBrainTrauma saved this brain ({producer})");
        }

        Span<byte> identity = stackalloc byte[48];
        id.Write(identity);
        int size = BinaryPrimitives.ReadInt32LittleEndian(header[12..]);
        long basis = BinaryPrimitives.ReadInt64LittleEndian(header[88..]);
        if (!header[24..72].SequenceEqual(identity) || BinaryPrimitives.ReadInt64LittleEndian(header[72..]) != epoch ||
            BinaryPrimitives.ReadInt64LittleEndian(header[80..]) != sequence || size <= 0 || size > Maximum ||
            basis < 0 || basis != 0 && (full || basis >= sequence))
        {
            throw new InvalidDataException("Mismatched identity, generation or checkpoint header");
        }

        Span<byte> digest = stackalloc byte[Digest];
        file.ReadExactly(digest);
        byte[] compressed = new byte[file.Length - file.Position];
        file.ReadExactly(compressed);
        byte[] state = new byte[size];
        using var decoder = new BrotliDecoder();
        if (decoder.Decompress(compressed, state, out int supplied, out int written) != System.Buffers.OperationStatus.Done ||
            supplied != compressed.Length || written != size)
        {
            throw new InvalidDataException("Damaged compressed checkpoint");
        }

        if (basis != 0)
        {
            Difference(state, Read(FileName(epoch, basis), epoch, basis, true).State);
        }

        if (!Checksum(header, state).AsSpan().SequenceEqual(digest))
        {
            throw new InvalidDataException("Checkpoint checksum mismatch");
        }

        return new ArchiveEntry(state, sequence, basis, (int)file.Length, producer);
    }

    internal void Reset()
    {
        EnsureAlive();
        long next = checked(Epoch + 1);
        Directory.CreateDirectory(Generation(next));
        if (File.Exists(committed))
        {
            File.Delete(committed);
        }

        if (File.Exists(ExportPath))
        {
            File.Delete(ExportPath);
        }

        foreach (long epoch in Numbers(Directory.EnumerateDirectories(directory)))
        {
            if (epoch >= next)
            {
                continue;
            }

            foreach (long sequence in Sequences(epoch))
            {
                File.Delete(FileName(epoch, sequence));
            }

            foreach (var pending in Directory.EnumerateFiles(Generation(epoch), "*.fbt.*.pending"))
            {
                File.Delete(pending);
            }
        }
    }

    private void EnsureAlive()
    {
        if (File.Exists(removed))
        {
            throw new InvalidDataException("This brain has been permanently removed");
        }
    }

    internal void Remove()
    {
        Span<byte> identity = stackalloc byte[48];
        id.Write(identity);
        Publish(removed, identity, default, default);
        File.Delete(committed);
        if (Directory.Exists(directory))
        {
            foreach (long epoch in Numbers(Directory.GetDirectories(directory)))
            {
                foreach (long sequence in Sequences(epoch))
                {
                    File.Delete(FileName(epoch, sequence));
                }

                string folder = Generation(epoch);
                foreach (var pending in Directory.GetFiles(folder, "*.fbt.*.pending"))
                {
                    File.Delete(pending);
                }
                if (!Directory.EnumerateFileSystemEntries(folder).Any())
                {
                    Directory.Delete(folder);
                }
            }

            if (!Directory.EnumerateFileSystemEntries(directory).Any())
            {
                Directory.Delete(directory);
            }
        }

        if (File.Exists(ExportPath))
        {
            File.Delete(ExportPath);
        }
    }
}
