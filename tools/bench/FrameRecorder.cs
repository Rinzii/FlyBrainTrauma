using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace FlyBrainTrauma;

internal sealed unsafe class FrameRecorder
{
    private readonly MemoryStream records;
    private readonly BinaryWriter writer;
    private readonly string path;
    private readonly List<ulong> seeds = new();
    private bool sealedFrames;

    private FrameRecorder(string path)
    {
        this.path = path;
        int frames = int.Parse(Environment.GetEnvironmentVariable("FBT_BENCH_TICKS")!) +
            int.Parse(Environment.GetEnvironmentVariable("FBT_BENCH_WARM")!) + 120;
        int count = int.Parse(Environment.GetEnvironmentVariable("FBT_BENCH_COUNT")!);
        records = new MemoryStream(checked(frames * (24 + count * 76) + 8));
        writer = new BinaryWriter(records);
        writer.Write("FBTPLAY1"u8);
    }

    internal static FrameRecorder? Open() => Environment.GetEnvironmentVariable("FBT_RECORD") is { Length: > 0 } path
        ? new FrameRecorder(path) : null;

    public void Bind(ulong seed) => seeds.Add(seed);

    public void Add(in FrameHeader frame, Observation* observations, Experience* experiences, uint count, int slots)
    {
        if (slots != seeds.Count)
        {
            throw new InvalidOperationException("A replay requires continuous bindings");
        }

        writer.Write(frame.UpdateIndex);
        writer.Write(frame.RoundEpoch);
        writer.Write(frame.StepsOwed);
        writer.Write(slots);
        writer.Write(count);
        writer.Write(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(seeds)));
        writer.Write(new ReadOnlySpan<byte>(observations, (int)count * sizeof(Observation)));
        writer.Write(new ReadOnlySpan<byte>(experiences, (int)count * sizeof(Experience)));
    }

    public void Seal()
    {
        if (sealedFrames)
        {
            return;
        }

        using var file = new FileStream(path, FileMode.CreateNew);
        records.WriteTo(file);
        writer.Dispose();
        sealedFrames = true;
    }
}
