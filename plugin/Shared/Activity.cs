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
    Requested,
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
    public const int StepRadix = 1 << 24;

    public static int Start(int page, int total) => System.Math.Clamp(page, 0, System.Math.Max(0, total - 1) / PageSize) * PageSize;
}
