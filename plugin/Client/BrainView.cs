using System;
using System.Globalization;

namespace FlyBrainTrauma;

internal sealed class BrainView
{
    public const int HistoryLength = 100;

    private const float StaleS   = 1f;
    private const float AskEveryS = 2f;
    private const float RunsFrom = 0.05f;

    private readonly float[] history = new float[HistoryLength];
    private readonly float[] activity = new float[HistoryLength];
    private readonly float[] durations = new float[HistoryLength];
    private readonly float[] lc4 = new float[HistoryLength];
    private readonly float[] lplc2 = new float[HistoryLength];
    private readonly bool[] gaps = new bool[HistoryLength];
    private readonly float[] values = new float[CrewStream.Width];
    private float age = float.PositiveInfinity;
    private int next;
    private float untilAsk;
    private float sinceStep;

    public bool HasServer => age < float.PositiveInfinity;
    public int Samples { get; private set; }
    public uint Frame { get; private set; }
    public ulong Step => (ulong)this[Signal.StepHigh] * CrewStream.StepRadix + (ulong)this[Signal.StepLow];
    public float Rate => this[Signal.Steps] > 0 ? this[Signal.Spikes] * 2000f / this[Signal.Steps] : 0f;
    public bool Waiting => sinceStep > StaleS;
    public float this[Signal signal] => values[(int)signal];

    private uint RequestedAndRecovery => (uint)this[Signal.RequestedAndRecovery];
    public uint Requested => RequestedAndRecovery & 15u;
    public uint RecoveryFlags => (RequestedAndRecovery >> 2) & CrewStream.RecoveryMask;
    public uint Discharges => RequestedAndRecovery >> 8;
    public string Recovery() => CrewStream.Recovery(RecoveryFlags, Discharges) + (Discharges == ushort.MaxValue ? "+" : "");

    public bool IsStale => age > StaleS;

    public bool HasBot => !IsStale && Bot != 0;

    public float this[Readout readout] => values[(int)readout];

    public ushort Bot => (ushort)this[Readout.Bot];

    public ushort Target => (ushort)this[Readout.Target];

    public ushort Goal => (ushort)this[Readout.Goal];

    public void Receive(ReadOnlySpan<float> reading, uint frame = 0)
    {
        bool isSameBot = HasBot && this[Readout.Bot] == reading[(int)Readout.Bot];
        ulong step = (ulong)reading[(int)Signal.StepHigh] * CrewStream.StepRadix + (ulong)reading[(int)Signal.StepLow];
        float elapsed = isSameBot ? ((long)step - (long)Step) / 2000f : 0f;
        bool reset = !isSameBot || reading[(int)Readout.Epoch] != this[Readout.Epoch] || elapsed is < 0f or > StaleS;
        if (reset)
        {
            ClearGraphs();
        }

        bool advanced = reset || elapsed > 0f;
        if (advanced)
        {
            sinceStep = 0f;
        }

        bool gap = !reset && step != Step + (ulong)reading[(int)Signal.Steps];

        // The bot can change jobs between neural steps.
        reading.CopyTo(values);
        age = 0f;
        Frame = frame;

        if (!HasBot || !advanced || this[Signal.Steps] == 0)
        {
            return;
        }

        int index = next;
        Samples = Math.Min(HistoryLength, Samples + 1);
        next = (next + 1) % HistoryLength;
        history[index] = this[Readout.GiantFiberHz];
        activity[index] = Rate;
        durations[index] = this[Signal.Steps] / 2000f;
        lc4[index] = Math.Max(this[Readout.Lc4LeftHz], this[Readout.Lc4RightHz]);
        lplc2[index] = Math.Max(this[Readout.Lplc2LeftHz], this[Readout.Lplc2RightHz]);
        gaps[index] = gap;
    }

    public void Advance(float deltaTime)
    {
        bool fresh = !IsStale;
        age += deltaTime;
        sinceStep += deltaTime;
        untilAsk = fresh && IsStale ? 0f : untilAsk - deltaTime;
    }

    public bool RenewWatch()
    {
        if (untilAsk > 0f)
        {
            return false;
        }

        untilAsk = AskEveryS;
        return true;
    }

    public void Forget()
    {
        Array.Clear(values);
        age = float.PositiveInfinity;
        untilAsk = 0f;
        sinceStep = 0f;
        Frame = 0;
        ClearGraphs();
    }

    private void ClearGraphs()
    {
        next = Samples = 0;
        Array.Clear(history);
        Array.Clear(activity);
        Array.Clear(durations);
        Array.Clear(lc4);
        Array.Clear(lplc2);
        Array.Clear(gaps);
    }

    public float History(int index) => history[(next + index) % HistoryLength];

    public float Activity(int index) => activity[(next + index) % HistoryLength];
    public bool Gap(int index) => gaps[(next + index) % HistoryLength];
    public float RatePeak => Peak(activity);
    public float EscapePeak => Peak(history);
    public float Lc4Peak => Peak(lc4);
    public float Lplc2Peak => Peak(lplc2);

    public float HistorySeconds
    {
        get
        {
            float seconds = 0f;
            foreach (float duration in durations)
            {
                seconds += duration;
            }

            return seconds;
        }
    }

    private static float Peak(float[] series)
    {
        float highest = 0f;
        foreach (float value in series)
        {
            highest = Math.Max(highest, value);
        }

        return highest;
    }

    public string Sees(string? name)
    {
        if (Target == 0)
        {
            return "nobody";
        }

        float closing = this[Readout.ClosingMps];
        string motion = MathF.Abs(closing) < 0.1f ? "still" : closing > 0f ? Text($"closing {closing:0.0} m/s") : Text($"leaving {-closing:0.0} m/s");

        return Text($"{name ?? "someone"}  {this[Readout.DistanceM]:0.0} m, {motion}");
    }

    public string GoalName(string? name) => Goal == 0 ? Task == CrewTask.Wait ? "ordered position" : "none" :
        string.IsNullOrWhiteSpace(name) ? $"#{Goal}" : name;

    public CrewTask? Task => this[Readout.Task] == 0f ? null : (CrewTask)((int)this[Readout.Task] - 1);

    public string TaskName() => Task switch
    {
        CrewTask.Safety => "Reach safety",
        CrewTask.Fire => "Put out fire",
        CrewTask.Leak => "Seal leak",
        CrewTask.Repair => "Repair equipment",
        CrewTask.Rescue => "Rescue crewmate",
        CrewTask.Combat => "Fight threat",
        CrewTask.Operate => "Operate equipment",
        CrewTask.Follow => "Follow",
        CrewTask.Wait => "Wait",
        CrewTask.Fetch => "Fetch item",
        CrewTask.Inspect => "Inspect room",
        CrewTask.Socialize => "Visit crewmate",
        CrewTask.Shutdown => "Shut down reactor",
        CrewTask.Check => "Check equipment",
        CrewTask.Oxygen => "Replace oxygen tank",
        CrewTask.DivingGear => "Find diving gear",
        CrewTask.Retreat => "Retreat",
        CrewTask.Undress => "Put diving suit away",
        CrewTask.Tidy => "Tidy up",
        CrewTask.Defend => "Man turret",
        CrewTask.Drain => "Pump out water",
        CrewTask.Reload => "Load ammunition",
        CrewTask.Respond => "Answer a call",
        CrewTask.Errand => "Carry out order",
        CrewTask.Prune => "Burn back growth",
        CrewTask.Pastime => "Off duty",
        _ => this[Readout.Escape] > 0f ? "Escape" : "None"
    };

    public static string RoomName(string? landmark, float height, float low, float high, ushort id)
    {
        float level = high > low ? (height - low) / (high - low) : 0.5f;
        string deck = level < 1f / 3f ? "Lower" : level > 2f / 3f ? "Upper" : "Main";
        return string.IsNullOrWhiteSpace(landmark) ? $"{deck} deck, room #{id}" : $"{deck} deck by {landmark}";
    }

    public string Drives() => Text($"DNa02 {this[Readout.Approach]:+0.00;-0.00;0.00}  MN9 {this[Readout.ActHz]:0} Hz");

    public string Decides()
    {
        if (this[Readout.Muted] != 0f)
        {
            return "muted";
        }

        float walk = this[Readout.Walk];
        string side = walk > 0f ? "right" : "left";
        float escape = this[Readout.Escape];
        if (escape > 0f)
        {
            string action = MathF.Abs(walk) < RunsFrom ? "stays put" : $"flees {side}";

            return Text($"{action}  thrust {escape:0.00}  turn {this[Readout.Turn]:0.00}");
        }

        return (CrewPhase)this[Readout.Phase] switch
        {
            CrewPhase.Looking when this[Signal.LeftCue] > 0f || this[Signal.RightCue] > 0f => "considering work",
            CrewPhase.Navigating => MathF.Abs(walk) < RunsFrom ? "navigating" : $"approaching {side}",
            CrewPhase.InReach => Task == CrewTask.Wait ? "holding position" : "in reach",
            CrewPhase.Working => "working",
            CrewPhase.Escaping => "escaping",
            CrewPhase.Muted => "muted",
            CrewPhase.Loading => "loading memory",
            CrewPhase.Blocked => "blocked by memory load",
            CrewPhase.Unavailable => "unable to act",
            CrewPhase.Failed => "objective failed",
            CrewPhase.Finished => "finished",
            CrewPhase.Busy => "busy",
            _ => "looking for work"
        };
    }

    public string Pace()
    {
        string speed = sinceStep > StaleS ? "awaiting step" : Text($"{this[Readout.Speed]:0.00}x game");
        return Text($"epoch {this[Readout.Epoch]:0}  {this[Readout.BrainSeconds]:0.0} s  {speed}");
    }

    public string Weights() => Text($"labile {this[Readout.Labile]:0.00}  stable {this[Readout.Stable]:0.00}");

    public string Regions() => Text($"{this[Readout.RegionalTotal]:0} total  {this[Readout.RegionalActive]:0} active  {this[Readout.RegionalSuspended]:0} suspended");

    public string Archives() => Text($"{this[Readout.RegionalArchived]:0} archived  {this[Readout.RegionalLoading]:0} loading  {this[Readout.RegionalFailed]:0} failed");

    public string Standby()
    {
        if (!HasServer || IsStale)
        {
            return !HasServer ? "Fly brain overlay: waiting for the server" : "Fly brain overlay: the server went quiet";
        }

        return this[Readout.RegionalTotal] > 0f ? $"Regional brains  {Regions()}\n{Archives()}" : "Fly brain overlay: no crewmate is bound";
    }

    private bool UsesGpu => DeviceReading.IsGpu((uint)this[Readout.Backend]);
    private bool HasBusy => this[Readout.GpuBusy] is >= 0f and <= 1f;

    public string Backend()
    {
        if (!UsesGpu)
        {
            return this[Readout.Backend] == 1f ? "CPU" : "unavailable";
        }

        string mode = DeviceReading.BackendName((uint)this[Readout.Backend]);
        string busy = HasBusy ? Text($"{this[Readout.GpuBusy]:0.0%} busy") : "busy unavailable";

        return Text($"{mode}  {busy}  {this[Readout.DeviceMiB]:0.0} MiB allocated");
    }

    public string GpuTime()
    {
        if (!UsesGpu)
        {
            return "unavailable";
        }

        string sync = Text($"sync {this[Readout.SyncMs]:0.00} ms");
        if (!HasBusy && this[Readout.KernelMs] <= 0f)
        {
            return this[Readout.SyncMs] > 0f ? sync : "unavailable";
        }

        string timing = this[Readout.Backend] == 4f ? "elapsed" : "kernel";
        return Text($"{timing} {this[Readout.KernelMs]:0.00} ms  {sync}");
    }

    private static string Text(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
