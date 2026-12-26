using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FlyBrainTrauma;

public sealed class BrainEngine : IDisposable
{
    private readonly BrainBatch batch;
    private BrainBatch.Slot? brain;

    private BrainEngine(string graphPath) => batch = BrainBatch.Load(graphPath);

    public static BrainEngine Load(string graphPath) => new(graphPath);
    public ulong UpdateIndex => batch.UpdateIndex;
    public ulong LagSteps => batch.LagSteps;
    public float Speed() => batch.Speed();
    public void Dispose() => batch.Dispose();

    public void StartBrain(ulong seed)
    {
        brain?.Dispose();
        brain = batch.StartBrain(seed);
    }

    public void Mute(bool muted) => Brain.Mute(muted);
    public void Reset() => Brain.Reset();

    public bool Submit(uint round, Stimulus? seen, CrewStimulus crew = default)
    {
        Brain.Observe(seen, crew);
        batch.Submit(round);
        return true;
    }

    public Command? Poll()
    {
        batch.Poll();
        return Brain.Latest;
    }

    private BrainBatch.Slot Brain => brain ?? throw new InvalidOperationException("Start a brain first.");
}

internal readonly record struct ComputeOptions(uint Backend, uint Workers, uint Threads, uint Reserve = 0)
{
    public uint Requested => Backend == 0 ? ServerBackend(Environment.GetEnvironmentVariable("FBT_BACKEND")) : Backend;

    internal static uint ServerBackend(string? setting)
        => string.IsNullOrWhiteSpace(setting) ? DeviceReading.Auto : BrainBatch.ChooseBackend(setting);
}

public sealed unsafe partial class BrainBatch : IDisposable
{
    private const uint Ok = 0;
    private const uint CapacityReached = 3;
    private const uint WrongState = 4;
    private const uint InternalError = 6;
    private const ushort LoomingKind = 1;
    private const ushort CrewKind = 2;
    private const ushort ContactKind = 3;
    internal const uint StepsPerSecond = 2000;
    private const uint UpdatesPerSecond = 60;
    private const uint StepsPerWindow = 4;
    private const uint ShutdownMs = 2000;
    public const int MaxBrains = 512;

    public sealed partial class Slot : IDisposable
    {
        private readonly BrainBatch batch;
        internal readonly ulong Id;
        internal Stimulus? Seen;
        internal CrewStimulus Crew;
        internal ulong Since;
        private ulong inspectUntil;
        private SpikeWindow window;

        internal Slot(BrainBatch batch, ulong id)
        {
            this.batch = batch;
            Id = id;
            Since = batch.UpdateIndex;
        }

        public Command? Latest { get; internal set; }
        internal uint Discharges { get; private set; }

        internal SpikeWindow Sample()
        {
            SpikeWindow captured = batch.UpdateIndex < inspectUntil ? window : default;
            inspectUntil = batch.UpdateIndex + 24;
            window = default;
            return captured;
        }

        internal void Receive(in Command command)
        {
            if ((command.Flags & 32u) != 0)
            {
                ++Discharges;
            }

            if (batch.UpdateIndex < inspectUntil)
            {
                window.Add(command);
            }

            Latest = command;
        }

        public void Observe(Stimulus? seen, CrewStimulus crew = default)
        {
            Seen = seen;
            Crew = crew;
            if (batch.UpdateIndex < inspectUntil)
            {
                window.Observe(crew);
            }
        }

        public void Mute(bool muted)
        {
            Check(MuteChannel(batch.engine, Id, muted ? 1u : 0u), "mute the brain");
            Since = batch.UpdateIndex;
            Latest = null;
            window = default;
        }

        public void Rouse() => Check(RouseBrain(batch.engine, Id), "rouse the brain");

        public void Reset()
        {
            Check(ResetBrain(batch.engine, Id), "reset the brain");
            ClearHistory();
        }

        internal void ClearHistory()
        {
            Since = batch.UpdateIndex;
            Latest = null;
            Discharges = 0;
            window = default;
            Seen = null;
            Crew = default;
        }

        public void Dispose()
        {
            if (batch.slots.Remove(Id))
            {
                Check(ReleaseBrain(batch.engine, Id), "release the brain");
                Latest = null;
            }
        }
    }

#if FBT_PROFILE
    private readonly FrameRecorder? recorder = FrameRecorder.Open();
    internal void EndRecording() => recorder?.Seal();
#endif
    private readonly SortedList<ulong, Slot> slots = new();
    private IntPtr engine;
    private ulong lastBrainId;
    private ulong stepsAsked;
    private ulong speedAsked;
    private ulong speedDone;

    private BrainBatch(IntPtr engine) => this.engine = engine;

    public ulong UpdateIndex { get; private set; }

    public ulong LagSteps { get; private set; }
    public double WaitMs { get; private set; }

    public DeviceReading Device
    {
        get
        {
            Check(ReadDevice(engine, out DeviceReading device), "read the backend");

            return device;
        }
    }

    internal static uint ChooseBackend(string? setting) => setting?.Trim().ToLowerInvariant() switch
    {
        null or "" or "cpu" => DeviceReading.Cpu,
        "hip" => DeviceReading.Hip,
        "auto" => DeviceReading.Auto,
        "metal" => DeviceReading.Metal,
        "cuda" => DeviceReading.Cuda,
        _ => throw new ArgumentException("FBT_BACKEND must be cpu, hip, cuda, metal or auto")
    };

    public static BrainBatch Load(string graphPath)
        => Load(graphPath, new ComputeOptions(ChooseBackend(Environment.GetEnvironmentVariable("FBT_BACKEND")), 0, 0));

    internal static BrainBatch Load(string graphPath, ComputeOptions settings)
    {
        uint depth = uint.TryParse(Environment.GetEnvironmentVariable("FBT_QUEUE_FRAMES"), out uint frames) && frames is >= 1 and <= 16 ? frames : 4;
        uint backend = settings.Requested;
        var config = new EngineConfig { AbiVersion = AbiCheck.ExpectedAbiVersion, Backend = backend, FrameCapacity = depth, RecordsPerFrame = MaxBrains, CommandCapacity = (depth + 2) * MaxBrains };
        Check(Create(config, out IntPtr created), "create the engine");
        var loaded = new BrainBatch(created);
        try
        {
            loaded.Configure(settings);
            Check(LoadGraph(created, graphPath), $"load {graphPath}");
        }
        catch
        {
            loaded.Dispose();

            throw;
        }

        return loaded;
    }

    internal void Configure(ComputeOptions settings)
        => Check(ConfigureEngine(engine, settings.Requested, settings.Workers, settings.Threads, settings.Reserve), "configure the simulation");

    public void ResetAll()
    {
        Check(ResetBrains(engine), "reset the crew brains");
        foreach (Slot slot in slots.Values)
        {
            slot.ClearHistory();
        }
    }

    public Slot StartBrain(ulong seed)
    {
        if (slots.Count == MaxBrains)
        {
            throw new InvalidOperationException($"All {MaxBrains} brains are in use.");
        }

        ulong id = ++lastBrainId;
        var config = new BrainConfig { BrainId = id, BodyHandle = id, Seed = seed, BindingVersion = 1 };
        Check(CreateBrain(engine, config), "create a brain");
        var slot = new Slot(this, id);
        slots.Add(id, slot);
#if FBT_PROFILE
        recorder?.Bind(seed);
#endif
        return slot;
    }

    private bool TryBegin(in FrameHeader header, out Observation* records)
    {
        uint begun = BeginFrame(engine, header, out records, out _);
        if (begun == CapacityReached)
        {
            return false;
        }

        Check(begun, "begin a frame");
        return true;
    }

    public void Submit(uint round)
    {
        // Round the total to avoid drift.
        ulong due = (UpdateIndex + 1) * StepsPerSecond / UpdatesPerSecond / StepsPerWindow * StepsPerWindow;
        uint steps = (uint)(due - stepsAsked);
        var header = new FrameHeader { UpdateIndex = UpdateIndex, RoundEpoch = round, StepsOwed = steps };
        WaitMs = 0;
        if (!TryBegin(header, out Observation* records))
        {
            long start = Stopwatch.GetTimestamp();
            Check(WaitFrame(engine, header, out records, out _), "wait for a frame");
            WaitMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }

        Check(BeginExperiences(engine, out Experience* experiences), "begin reinforcement input");
        uint count = 0;
        for (int i = 0; i < slots.Count; ++i)
        {
            Slot slot = slots.GetValueAtIndex(i);
            Stimulus? seen = slot.Seen;
            CrewStimulus crew = slot.Crew;

            // Skipping a record leaves learning on.
            if (!seen.HasValue && crew == default && Learning)
            {
                continue;
            }

            slot.Seen = null;
            slot.Crew = default;
            experiences[count] = crew.Experience with { Freeze = Learning ? crew.Experience.Freeze : 1u };
            ushort kind = crew.Contact ? ContactKind : crew == default ? LoomingKind : CrewKind;
            ref Observation record = ref records[count++];
            record = new Observation { BrainId = slot.Id, BodyHandle = slot.Id, BindingVersion = 1, Kind = kind };

            Stimulus stimulus = seen.GetValueOrDefault();
            record.Values[0] = stimulus.SizeDeg;
            record.Values[1] = stimulus.ExpansionDegPerS;
            record.Values[2] = stimulus.BearingDeg;
            record.Values[3] = stimulus.Contrast;
            record.Values[4] = crew.Left;
            record.Values[5] = crew.Right;
        }

#if FBT_PROFILE
        recorder?.Add(header, records, experiences, count, slots.Count);
#endif
        Check(SubmitFrame(engine, count), "submit a frame");
        ++UpdateIndex;
        stepsAsked += steps;
    }

    public void Poll()
    {
        Check(PollCommands(engine, out Command* records, out uint count, out PollStatus status), "poll the commands");
        for (int i = 0; i < slots.Count; ++i)
        {
            slots.GetValueAtIndex(i).Latest = null;
        }

        // The HUD needs every slice, oldest first.
        for (uint i = 0; i < count; ++i)
        {
            ref Command command = ref records[i];
            if (slots.TryGetValue(command.BrainId, out Slot? slot) && command.BodyHandle == slot.Id &&
                command.BindingVersion == 1 && command.UpdateIndex >= slot.Since)
            {
                slot.Receive(command);
            }
        }

        LagSteps = status.LagSteps;
        Check(ReleaseCommands(engine), "release the commands");
    }

    internal Stats Statistics()
    {
        uint status = ReadStats(engine, out Stats stats);
        if (status == InternalError)
            throw new TrialBackendException($"Worker failed during {WorkerDetail()}.");

        Check(status, "read the statistics");
        return stats;
    }

    public float Speed()
    {
        Stats stats = Statistics();
        ulong asked = stepsAsked - speedAsked;
        ulong done = stats.StepsCompleted - speedDone;
        speedAsked = stepsAsked;
        speedDone = stats.StepsCompleted;

        return asked == 0 ? 0f : (float)done / asked;
    }

    public void Dispose()
    {
        while (!TryShutdown(ShutdownMs))
        {
        }
    }

    internal bool TryShutdown(uint timeoutMs)
    {
        if (engine == IntPtr.Zero) return true;

        uint status = Shutdown(engine, timeoutMs);
        if (status == WrongState) return false;

        Check(status, "shut down the engine");
        engine = IntPtr.Zero;
        slots.Clear();
#if FBT_PROFILE
        recorder?.Seal();
#endif
        return true;
    }

    private static void Check(uint status, string attempt)
    {
        if (status != Ok)
        {
            throw new InvalidOperationException($"libfbt could not {attempt} (status {status})");
        }
    }

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_engine_create")]
    private static partial uint Create(in EngineConfig config, out IntPtr engine);

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_engine_configure_host")]
    private static partial uint ConfigureEngine(IntPtr engine, uint backend, uint workers, uint threads, uint reserve);

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_engine_shutdown")]
    private static partial uint Shutdown(IntPtr engine, uint timeoutMs);

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_graph_load", StringMarshalling = StringMarshalling.Utf8)]
    private static partial uint LoadGraph(IntPtr engine, string path);

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_brain_create")]
    private static partial uint CreateBrain(IntPtr engine, in BrainConfig config);

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_brain_release")]
    private static partial uint ReleaseBrain(IntPtr engine, ulong brainId);

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_brain_rouse")]
    private static partial uint RouseBrain(IntPtr engine, ulong brainId);

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_brain_reset")]
    private static partial uint ResetBrain(IntPtr engine, ulong brainId);

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_brains_reset_all")]
    private static partial uint ResetBrains(IntPtr engine);

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_channel_mute")]
    private static partial uint MuteChannel(IntPtr engine, ulong brainId, uint muted);

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_frame_begin")]
    private static partial uint BeginFrame(IntPtr engine, in FrameHeader header, out Observation* records, out uint capacity);

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_frame_wait")]
    private static partial uint WaitFrame(IntPtr engine, in FrameHeader header, out Observation* records, out uint capacity);

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_frame_submit")]
    private static partial uint SubmitFrame(IntPtr engine, uint count);

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_frame_experiences")]
    private static partial uint BeginExperiences(IntPtr engine, out Experience* experiences);

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_commands_poll")]
    private static partial uint PollCommands(IntPtr engine, out Command* records, out uint count, out PollStatus status);

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_commands_release")]
    private static partial uint ReleaseCommands(IntPtr engine);

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_device_read")]
    private static partial uint ReadDevice(IntPtr engine, out DeviceReading device);

    [LibraryImport(AbiCheck.LibraryName, EntryPoint = "fbt_stats_read")]
    private static partial uint ReadStats(IntPtr engine, out Stats stats);
}
