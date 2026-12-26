namespace FlyBrainTrauma;

internal enum Signal
{
    Steps = (int)Readout.Count,
    Slices,
    Spikes,
    GiantSpikes,
    LeftTurns,
    RightTurns,
    PeakThrust,
    SliceMs,
    StepLow,
    StepHigh,
    People,
    Threats,
    LeftCue,
    RightCue,
    Contact,
    Reward,
    Punishment,
    Learning,
    Workers,
    RequestedAndRecovery,
    Fallback,
    Queued,
    WorkerMs,
    Count
}

internal static class CrewStream
{
    public const int PerPacket = 4;
    public const int PageSize = 16;
    public const int Width = (int)Signal.Count;
    public const int MaxValues = Width * PerPacket;

    // Each float can hold 24 bits of the step count exactly.
    public const int StepRadix = 1 << 24;

    public const uint Discharge = 32u;
    public const uint RecoveryMask = 4u | 8u | 16u | Discharge;

    public static float PackRecovery(uint requested, uint flags, uint discharges) =>
        (requested & 15u) | ((flags & RecoveryMask) << 2) | (System.Math.Min(discharges, ushort.MaxValue) << 8);

    public static string Recovery(uint flags, uint discharges)
    {
        string state = (flags & Discharge) != 0 ? "discharging" : (flags & 8u) != 0 ? "quiet recovery" :
            (flags & 16u) != 0 ? "restoring input" : (flags & 4u) != 0 ? "overload" : "normal";
        return $"{state}  discharges {discharges}";
    }

    public static int Start(int page, int total) => System.Math.Clamp(page, 0, System.Math.Max(0, total - 1) / PageSize) * PageSize;
}
