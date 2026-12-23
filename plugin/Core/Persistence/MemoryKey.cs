using System;
using System.Buffers.Binary;
using System.IO;

namespace FlyBrainTrauma;

internal readonly record struct MemoryKey(uint Abi, uint Format)
{
    public static readonly MemoryKey Current = new(AbiCheck.ExpectedAbiVersion, AbiCheck.ExpectedMemoryVersion);
    public static readonly Version Release = typeof(MemoryKey).Assembly.GetName().Version!;

    public bool ReadsLegacy => Abi == 2 && Format == 1;
    public override string ToString() => FormattableString.Invariant($"ABI {Abi}, memory v{Format}");

    public string DirectoryName(string campaign) =>
        Path.Combine(campaign, FormattableString.Invariant($"abi-{Abi}"), FormattableString.Invariant($"memory-v{Format}"));

    public void Write(Span<byte> header)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(header, Abi);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], Format);
        BinaryPrimitives.WriteUInt16LittleEndian(header[8..], checked((ushort)Release.Major));
        BinaryPrimitives.WriteUInt16LittleEndian(header[10..], checked((ushort)Release.Minor));
        BinaryPrimitives.WriteUInt16LittleEndian(header[12..], checked((ushort)Release.Build));
        BinaryPrimitives.WriteUInt16LittleEndian(header[14..], checked((ushort)Release.Revision));
    }

    public Version Check(ReadOnlySpan<byte> header)
    {
        var saved = new MemoryKey(BinaryPrimitives.ReadUInt32LittleEndian(header), BinaryPrimitives.ReadUInt32LittleEndian(header[4..]));
        if (saved != this)
        {
            throw new InvalidDataException($"Checkpoint needs {saved}. This engine uses {this}.");
        }

        return new Version(BinaryPrimitives.ReadUInt16LittleEndian(header[8..]), BinaryPrimitives.ReadUInt16LittleEndian(header[10..]),
            BinaryPrimitives.ReadUInt16LittleEndian(header[12..]), BinaryPrimitives.ReadUInt16LittleEndian(header[14..]));
    }
}
