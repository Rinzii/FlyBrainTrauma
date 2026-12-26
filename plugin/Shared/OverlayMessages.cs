using Barotrauma;

namespace FlyBrainTrauma;

public enum OverlayHeader
{
    Version = 0,
    Watch = 1,
    Matrix = 2,
    Population = 3,
    Payroll = 4,
    Last = 255,
}

internal static class OverlayCommand
{
    public const string Name = "fbthud";
    public const string Help = "fbt debug hud [all|compact|detailed|focus|matrix|next|prev|off]. Use fbt watch <name> to pick a fly. fbt benchmark [full|status|cancel|apply|reset], fbt backend [auto].";
}

public struct VersionMessage : INetSerializableStruct
{
    [NetworkSerialize] public uint Format;
    [NetworkSerialize] public string Version;

    internal static VersionMessage Current => new() { Format = OverlayFormat.Number, Version = OverlayFormat.Version };
}

public struct WatchRequest : INetSerializableStruct
{
    [NetworkSerialize] public bool On;
    [NetworkSerialize] public bool Matrix;
    [NetworkSerialize] public bool Focus;
    [NetworkSerialize] public ushort Page;
}

public struct PayrollMessage : INetSerializableStruct
{
    [NetworkSerialize(ArrayMaxSize = 256)] public ushort[] Flies;
}

public struct PopulationMessage : INetSerializableStruct
{
    [NetworkSerialize] public uint Frame;
    [NetworkSerialize] public ushort First;
    [NetworkSerialize] public ushort Total;
    [NetworkSerialize] public ushort Watched;
    [NetworkSerialize(ArrayMaxSize = CrewStream.MaxValues)] public float[] Values;
}

public struct MatrixMessage : INetSerializableStruct
{
    [NetworkSerialize] public ushort Bot;
    [NetworkSerialize] public uint Epoch;
    [NetworkSerialize] public ulong Start;
    [NetworkSerialize] public ulong End;
    [NetworkSerialize] public uint Missed;
    [NetworkSerialize] public uint Backend;
    [NetworkSerialize] public float Milliseconds;
    [NetworkSerialize] public ushort Varying;
    [NetworkSerialize] public float MeanAbsolute;
    [NetworkSerialize(ArrayMaxSize = 10)] public long[] BodyIds;
    [NetworkSerialize(ArrayMaxSize = 10)] public ushort[] Indices;
    [NetworkSerialize(ArrayMaxSize = 10)] public float[] Rates;
    [NetworkSerialize(ArrayMaxSize = 100)] public float[] Coefficients;
}
