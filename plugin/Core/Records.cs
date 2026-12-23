using System.Runtime.InteropServices;

namespace FlyBrainTrauma;

public enum RecordType : uint
{
    Observation  = 1,
    Command      = 2,
    FrameHeader  = 3,
    EngineConfig = 4,
    BrainConfig  = 5,
    Stats        = 6,
    PollStatus   = 7,
}

[StructLayout(LayoutKind.Sequential)]
public readonly record struct Experience(uint Left, uint Right, uint Reward = 0, uint Punishment = 0, uint Freeze = 0);

public readonly record struct CrewStimulus(float Left, float Right, bool Contact, Experience Experience = default);

[StructLayout(LayoutKind.Sequential)]
public struct MemoryReading
{
    public ulong Step;
    public ulong Pairings;
    public uint Modified;
    public uint Kenyon;
    public uint Avoidance;
    public uint Attraction;
    public float Appetitive;
    public float Aversive;
    public float Left;
    public float Right;
    public float Labile;
    public float Stable;
    public float Fatigue;
    public float Consolidated;
    public float Forgotten;
    public uint Eligible;
}

[StructLayout(LayoutKind.Sequential)]
public struct EngineConfig
{
    public uint AbiVersion;
    public uint Backend;
    public uint FrameCapacity;
    public uint RecordsPerFrame;
    public uint CommandCapacity;
}

[StructLayout(LayoutKind.Sequential)]
public struct BrainConfig
{
    public ulong BrainId;
    public ulong BodyHandle;
    public ulong Seed;
    public uint BindingVersion;
    public uint Reserved;
}

[StructLayout(LayoutKind.Sequential)]
public struct FrameHeader
{
    public ulong UpdateIndex;
    public uint RoundEpoch;
    public uint StepsOwed;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct Observation
{
    public ulong BrainId;
    public ulong BodyHandle;
    public uint BindingVersion;
    public ushort Slot;
    public ushort Kind;
    public fixed float Values[6];
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct Command
{
    public ulong BrainId;
    public ulong BodyHandle;
    public ulong NeuralStep;
    public ulong Sequence;
    public ulong UpdateIndex;
    public uint RoundEpoch;
    public uint BindingVersion;
    public ushort Slot;
    public ushort Kind;
    public uint Flags;
    public float Thrust;
    public float Turn;
    public fixed float Lc4Hz[2];
    public fixed float Lplc2Hz[2];
    public uint GiantFiberSpikes;
    public fixed uint TurnSpikes[2];
    public uint SliceSpikes;
    public uint SliceSteps;
    public float SliceWallMs;
    public float Approach;
    public float ActHz;
}

[StructLayout(LayoutKind.Sequential)]
public struct PollStatus
{
    public ulong NewestUpdateIndex;
    public ulong LagSteps;
    public ulong FramesRefused;
    public uint QueuedFrames;
    public uint Reserved;
}

[StructLayout(LayoutKind.Sequential)]
public struct Stats
{
    public ulong FramesSubmitted;
    public ulong FramesRefused;
    public ulong SlicesCompleted;
    public ulong CommandsPublished;
    public ulong CommandsDropped;
    public ulong RecordsRejected;
    public ulong StepsCompleted;
    public ulong StepsOwed;
    public ulong GraphChecksum;
    public ulong MotorMapHash;
    public double SliceWallMsTotal;
    public double SliceWallMsMax;
}
