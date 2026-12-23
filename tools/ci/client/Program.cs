using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Barotrauma;
using Barotrauma.Networking;
using FlyBrainTrauma;

AssemblyLoadContext.Default.Resolving += (context, name) =>
{
    string file = name.Name == "FlyBrainTrauma.Client" ? args[1] : Path.Combine(args[0], name.Name + ".dll");
    return File.Exists(file) ? context.LoadFromAssemblyPath(Path.GetFullPath(file)) : null;
};

Run(args);

[MethodImpl(MethodImplOptions.NoInlining)]
static void Run(string[] args)
{
    CrewSmoke.Check(args);

    var watch = Wire.RoundTrip(new WatchRequest { On = true, Details = true, Matrix = true });
    if (!watch.On || !watch.Details || !watch.Matrix)
    {
        throw new InvalidDataException("Matrix subscription changed");
    }

    var reading = Wire.RoundTrip(new ReadingMessage { Values = [14f, 7.5f, -0.25f] });
    if (!reading.Values.SequenceEqual(new[] { 14f, 7.5f, -0.25f }))
    {
        throw new InvalidDataException("HUD reading changed");
    }

    foreach (int size in new[] { 10, 1, 0 })
    {
        var frame = new MatrixMessage
        {
            Bot = 901,
            Epoch = 2,
            Start = 2600,
            End = 6600,
            Missed = 4,
            Backend = 4,
            Milliseconds = 2.375f,
            Varying = (ushort)size,
            MeanAbsolute = 0.457f,
            BodyIds = Enumerable.Range(0, size).Select(i => 9900000000000L + i).ToArray(),
            Indices = Enumerable.Range(0, size).Select(i => (ushort)(511 - i)).ToArray(),
            Rates = Enumerable.Range(0, size).Select(i => 52.5f + i).ToArray(),
            Coefficients = Enumerable.Range(0, size * size).Select(i => (i - 50) / 50f).ToArray()
        };

        var received = Wire.RoundTrip(frame);
        if (received.Bot != frame.Bot || received.Epoch != frame.Epoch || received.Start != frame.Start ||
            received.End != frame.End || received.Missed != frame.Missed || received.Backend != frame.Backend ||
            received.Milliseconds != frame.Milliseconds || received.Varying != frame.Varying ||
            received.MeanAbsolute != frame.MeanAbsolute || !received.BodyIds.SequenceEqual(frame.BodyIds) ||
            !received.Indices.SequenceEqual(frame.Indices) || !received.Rates.SequenceEqual(frame.Rates) ||
            !received.Coefficients.SequenceEqual(frame.Coefficients))
        {
            throw new InvalidDataException("Matrix changed in transit");
        }
    }
}

internal static class Wire
{
    internal static T RoundTrip<T>(T message) where T : struct, INetSerializableStruct
    {
        var wire = new ReadWriteMessage();
        message.Write(wire);
        int bytes = wire.LengthBytes;
        wire.BitPosition = 0;
        var received = INetSerializableStruct.Read<T>(wire);
        Console.WriteLine($"{typeof(T).Name}    {bytes} bytes");
        return received;
    }
}
