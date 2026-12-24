namespace FlyBrainTrauma;

internal enum Readout
{
    Bot,
    Target,
    Muted,
    DistanceM,
    ClosingMps,
    Lc4LeftHz,
    Lc4RightHz,
    Lplc2LeftHz,
    Lplc2RightHz,
    GiantFiberHz,
    Thrust,
    Turn,
    Walk,
    Speed,
    BehindMs,
    Goal,
    Approach,
    ActHz,
    Acting,
    Escape,
    Epoch,
    BrainSeconds,
    Pairings,
    ModifiedWeights,
    Labile,
    Stable,
    WaitMs,
    Backend,
    GpuBusy,
    KernelMs,
    SyncMs,
    DeviceMiB,
    Task,
    Phase,
    RegionalActive,
    RegionalSuspended,
    RegionalArchived,
    RegionalLoading,
    RegionalFailed,
    RegionalTotal,
    Count,
}

internal enum CrewTask
{
    Safety,
    Fire,
    Leak,
    Repair,
    Rescue,
    Combat,
    Operate,
    Follow,
    Wait,
    Fetch,
    Inspect,
    Socialize,
    Shutdown,
    Check,
    Oxygen,
    DivingGear
}

internal enum CrewPhase
{
    Looking,
    Navigating,
    InReach,
    Working,
    Escaping,
    Muted,
    Loading,
    Blocked,
    Unavailable,
    Failed,
    Finished,
    Busy,
}

internal static class ReadoutSource
{
    public const string Slot = "FlyBrainTrauma.Readout";

    public static float[] Legacy(float[] values, bool details = false)
    {
        int count = details ? (int)Readout.RegionalActive : (int)Readout.Task;
        if (values.Length <= count)
        {
            return values;
        }

        return values[(int)Readout.Bot] == 0f ? [] : values[..count];
    }
}
