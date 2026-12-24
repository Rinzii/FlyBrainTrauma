using System;

namespace FlyBrainTrauma;

internal struct SpikeWindow
{
    public ulong End;
    public uint Steps;
    public uint Slices;
    public uint Flags;
    public uint Spikes;
    public uint Giant;
    public uint LeftTurns;
    public uint RightTurns;
    public float Lc4Left;
    public float Lc4Right;
    public float Lplc2Left;
    public float Lplc2Right;
    public float PeakThrust;
    public float WallMs;
    public float LeftCue;
    public float RightCue;
    public bool Contact;
    public uint Reward;
    public uint Punishment;

    public void Observe(in CrewStimulus crew)
    {
        LeftCue = Math.Max(LeftCue, crew.Left);
        RightCue = Math.Max(RightCue, crew.Right);
        Contact |= crew.Contact;
        Reward = Math.Max(Reward, crew.Experience.Reward);
        Punishment = Math.Max(Punishment, crew.Experience.Punishment);
    }

    public unsafe void Add(in Command command)
    {
        End = command.NeuralStep;
        Steps += command.SliceSteps;
        ++Slices;
        Flags |= command.Flags;
        Spikes += command.SliceSpikes;
        Giant += command.GiantFiberSpikes;
        LeftTurns += command.TurnSpikes[0];
        RightTurns += command.TurnSpikes[1];
        WallMs += command.SliceWallMs;

        Lc4Left = Math.Max(Lc4Left, command.Lc4Hz[0]);
        Lc4Right = Math.Max(Lc4Right, command.Lc4Hz[1]);
        Lplc2Left = Math.Max(Lplc2Left, command.Lplc2Hz[0]);
        Lplc2Right = Math.Max(Lplc2Right, command.Lplc2Hz[1]);
        PeakThrust = Math.Max(PeakThrust, command.Thrust);
    }
}
