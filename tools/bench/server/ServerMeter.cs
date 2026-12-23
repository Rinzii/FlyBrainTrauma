using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Barotrauma;
using Barotrauma.Plugins;
using FlyBrainTrauma;

namespace ServerMeter;

public sealed partial class ServerMeter : IBarotraumaPlugin
{
    private const string Slot = "FlyBrainTrauma.Profile";
    private const int Fields = (int)MeterField.Count;
    private const int Header = 15;
    private const int Width = Fields + Header;
    private readonly long[] current = new long[Fields];
    private string? path;
    private long[] samples = Array.Empty<long>();
    private ISimpleHookService? hooks;
    private int count;
    private int warm;
    private int bodies;
    private long before;
    private long cpuBefore;
    private long allocation;
    private bool closed;

    [DllImport("libSystem.dylib", EntryPoint = "clock_gettime_nsec_np")]
    private static extern long Cpu(int id);

    public void Init()
    {
        path = Environment.GetEnvironmentVariable("FBT_PROBE");
        if (path == null)
        {
            return;
        }

        warm = int.Parse(Environment.GetEnvironmentVariable("FBT_BENCH_WARM")!);
        int ticks = int.Parse(Environment.GetEnvironmentVariable("FBT_BENCH_TICKS")!);
        samples = new long[(warm + ticks) * Width];
        AppDomain.CurrentDomain.SetData(Slot, current);
        hooks = PluginServiceProvider.GetService<ISimpleHookService>();
        hooks.RegisterHook<PluginOnPreUpdateDelegate>(Before);
        hooks.RegisterHook<PluginOnPostUpdateDelegate>(After);
        hooks.RegisterHook<PluginRoundEndedDelegate>(End);
        Console.WriteLine($"FBT measurement armed {warm} warm {ticks} timed");
    }

    public void OnContentLoaded()
    {
    }

    private void Before(float dt)
    {
        before = Stopwatch.GetTimestamp();
        cpuBefore = Cpu(16);
        allocation = GC.GetAllocatedBytesForCurrentThread();
    }

    private void After(float dt)
    {
        long now = Stopwatch.GetTimestamp();
        if (closed || before == 0 || GameMain.GameSession is not { IsRunning: true, RoundEnding: false })
        {
            return;
        }

        if (count % 60 == 0)
        {
            bodies = GameSession.GetSessionCrewCharacters(CharacterType.Bot).Count();
        }

        if (bodies == 0 && count == 0)
        {
            return;
        }

        int offset = count * Width;
        long earliest = current[0] > 0 ? Math.Min(before, current[0]) : before;
        samples[offset] = earliest;
        samples[offset + 1] = now - earliest;
        samples[offset + 2] = now;
        samples[offset + 3] = Cpu(16) - cpuBefore;
        samples[offset + 4] = Cpu(12);
        samples[offset + 5] = GC.GetAllocatedBytesForCurrentThread() - allocation;
        samples[offset + 6] = GC.GetTotalAllocatedBytes(false);
        samples[offset + 7] = GC.CollectionCount(0);
        samples[offset + 8] = GC.CollectionCount(1);
        samples[offset + 9] = GC.CollectionCount(2);
        samples[offset + 10] = GC.GetTotalPauseDuration().Ticks;
        samples[offset + 11] = bodies;
        samples[offset + 12] = (long)Math.Round(Timing.TotalTime * 60000);
        samples[offset + 13] = Stopwatch.Frequency;
        samples[offset + 14] = count >= warm ? 1 : 0;
        current.CopyTo(samples, offset + Header);
        current[0] = 0;
        ++count;

        if (count * Width == samples.Length)
        {
            Seal();
        }
    }

    private void End(GameSession session) => Seal();

    private void Seal()
    {
        if (closed || count == 0 || path == null)
        {
            return;
        }

        closed = true;
        using (var writer = new StreamWriter(new FileStream(path, FileMode.CreateNew)))
        {
            writer.Write("start,duration,end,thread_ns,process_ns,allocated,allocated_all,gen0,gen1,gen2,gc100ns,bodies,game_60k,hz,timed");
            for (int field = 0; field < Fields; ++field)
            {
                writer.Write($",{(MeterField)field}");
            }
            writer.WriteLine();

            for (int i = 0; i < count; ++i)
            {
                writer.Write(samples[i * Width]);
                for (int j = 1; j < Width; ++j)
                {
                    writer.Write(',');
                    writer.Write(samples[i * Width + j]);
                }
                writer.WriteLine();
            }
        }

        Console.WriteLine($"FBT measurement sealed {count} ticks, {bodies} bodies");
    }

    public void Dispose()
    {
        Seal();
        AppDomain.CurrentDomain.SetData(Slot, null);
        hooks?.DeregisterHook<PluginOnPreUpdateDelegate>(Before);
        hooks?.DeregisterHook<PluginOnPostUpdateDelegate>(After);
        hooks?.DeregisterHook<PluginRoundEndedDelegate>(End);
    }
}
