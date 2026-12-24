using System.Linq;
using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class BrainViewTests
{
    private readonly BrainView view = new();

    private static float[] Reading(params (Readout Field, float Value)[] fields)
    {
        var values                 = new float[(int)Readout.Count];
        values[(int)Readout.Bot]   = 12f;
        foreach ((Readout field, float value) in fields)
        {
            values[(int)field] = value;
        }

        return values;
    }

    [Fact]
    public void WaitsUntilTheServerAnswers()
    {
        Assert.False(view.HasServer);
        Assert.False(view.HasBot);
        Assert.Contains("waiting for the server", view.Standby());

        view.Receive([]);
        Assert.True(view.HasServer);
        Assert.False(view.HasBot);
        Assert.Contains("no crewmate is bound", view.Standby());

        view.Receive(Reading());
        Assert.True(view.HasBot);
        Assert.Equal(12, view.Bot);
    }

    [Fact]
    public void AQuietServerHidesTheBot()
    {
        view.Receive(Reading());
        view.Advance(0.9f);
        Assert.True(view.HasBot);

        view.Advance(0.2f);
        Assert.False(view.HasBot);
        Assert.True(view.IsStale);
    }

    [Fact]
    public void AReadingOfAnotherLengthIsNotABot()
    {
        view.Receive([12f, 3f]);
        Assert.False(view.HasBot);
    }

    [Fact]
    public void TheNewestSampleIsLastInTheHistory()
    {
        for (int hz = 1; hz <= BrainView.HistoryLength + 5; ++hz)
        {
            view.Receive(Reading((Readout.GiantFiberHz, hz), (Readout.BrainSeconds, hz / 20f)));
        }

        Assert.Equal(6f, view.History(0));
        Assert.Equal(BrainView.HistoryLength + 5f, view.History(BrainView.HistoryLength - 1));
    }

    [Fact]
    public void AnotherBotStartsAnEmptyHistory()
    {
        view.Receive(Reading((Readout.GiantFiberHz, 50f)));
        view.Receive(Reading((Readout.Bot, 13f)));

        Assert.All(Enumerable.Range(0, BrainView.HistoryLength), i => Assert.Equal(0f, view.History(i)));
    }

    [Theory]
    [InlineData(3, 22f, 0f)]
    [InlineData(2, 8f, 0f)]
    [InlineData(2, 25f, 0f)]
    [InlineData(2, 22f, 1.1f)]
    public void BreaksHistoryWhenTheSameBotStartsOverOrGoesQuiet(int epoch, float seconds, float gap)
    {
        view.Receive(Reading((Readout.Epoch, 2f), (Readout.BrainSeconds, 21f), (Readout.GiantFiberHz, 100f), (Readout.Pairings, 5f)));
        view.Advance(gap);
        view.Receive(Reading((Readout.Epoch, epoch), (Readout.BrainSeconds, seconds), (Readout.GiantFiberHz, 3f)));

        Assert.All(Enumerable.Range(0, BrainView.HistoryLength - 1), i => Assert.Equal(0f, view.History(i)));
        Assert.Equal(3f, view.History(BrainView.HistoryLength - 1));
        Assert.Equal(0f, view[Readout.Pairings]);
    }

    [Theory]
    [InlineData(15)]
    [InlineData(19)]
    public void LegacyReadingsKeepTheOriginalSignalsWithoutInventingMeasurements(int length)
    {
        view.Receive(Reading((Readout.GpuBusy, 0.45f), (Readout.Backend, 2f)));
        view.Receive(Reading((Readout.Thrust, 1f), (Readout.Walk, 0.5f), (Readout.Speed, 0.75f), (Readout.BehindMs, 50f))[..length]);

        Assert.True(view.HasBot);
        Assert.Equal(length == 19, view.HasCrew);
        Assert.False(view.HasMetrics);
        Assert.Equal(0, view.Goal);
        Assert.StartsWith("flees right", view.Decides());
        Assert.Equal("0.75x game time, 50 ms behind", view.Pace());
    }

    [Theory]
    [InlineData(2.13f, "Ian  3.2 m, closing 2.1 m/s")]
    [InlineData(-1.5f, "Ian  3.2 m, leaving 1.5 m/s")]
    [InlineData(0.05f, "Ian  3.2 m, still")]
    public void SaysWhoItSeesAndHowTheyMove(float closing, string text)
    {
        view.Receive(Reading((Readout.Target, 9f), (Readout.DistanceM, 3.2f), (Readout.ClosingMps, closing)));
        Assert.Equal(text, view.Sees("Ian"));
    }

    [Fact]
    public void SeesNobodyWithoutATarget()
    {
        view.Receive(Reading());
        Assert.Equal("nobody", view.Sees(null));
    }

    [Theory]
    [InlineData(-1f, "flees left  thrust 1.00  turn -0.89")]
    [InlineData(0f, "stays put  thrust 1.00  turn -0.89")]
    [InlineData(0.6f, "flees right  thrust 1.00  turn -0.89")]
    public void SaysWhatTheBodyDoes(float walk, string text)
    {
        view.Receive(Reading((Readout.Walk, walk), (Readout.Thrust, 1f), (Readout.Escape, 1f), (Readout.Turn, -0.89f)));
        Assert.Equal(text, view.Decides());
    }

    [Fact]
    public void KeepsTheWorkTargetSeparateFromTheApproachingPerson()
    {
        view.Receive(Reading((Readout.Target, 9f), (Readout.Goal, 27f), (Readout.Approach, -0.6f), (Readout.ActHz, 28.3f)));
        Assert.Equal(9, view.Target);
        Assert.Equal(27, view.Goal);
        Assert.Equal("Pump", view.GoalName("Pump"));
        Assert.Equal("#27", view.GoalName(null));
        Assert.Equal("DNa02 -0.60  MN9 28 Hz", view.Drives());

        view.Receive(Reading());
        Assert.Equal("none", view.GoalName(null));
    }

    [Theory]
    [InlineData(0f, 0f, 0f, 0f, "stays put")]
    [InlineData(-0.6f, 0f, 0f, 0f, "approaches left")]
    [InlineData(0.6f, 0f, 0f, 0f, "approaches right")]
    [InlineData(0f, 0f, 1f, 0f, "working")]
    [InlineData(0.6f, 1f, 1f, 0f, "flees right  thrust 1.00  turn 0.00")]
    [InlineData(0.6f, 1f, 1f, 1f, "muted")]
    public void ShowsTheActiveDriveOnAnOlderServer(float walk, float escape, float acting, float muted, string text)
    {
        view.Receive(Reading((Readout.Walk, walk), (Readout.Thrust, 1f), (Readout.Escape, escape), (Readout.Acting, acting), (Readout.Muted, muted))[..32]);
        Assert.Equal(text, view.Decides());
    }

    [Fact]
    public void RenewsImmediatelyAfterSilenceAndOnRetoggle()
    {
        Assert.True(view.RenewWatch());
        view.Receive(Reading());
        view.Advance(0.9f);
        Assert.False(view.RenewWatch());
        view.Receive(Reading());
        view.Advance(0.9f);
        Assert.False(view.RenewWatch());
        view.Receive(Reading());
        view.Advance(0.3f);
        Assert.True(view.RenewWatch());
        view.Advance(0.8f);
        Assert.True(view.IsStale);
        Assert.True(view.RenewWatch());
        Assert.False(view.RenewWatch());
        Assert.Contains("server went quiet", view.Standby());
        view.Forget();
        Assert.Contains("waiting for the server", view.Standby());
        Assert.True(view.RenewWatch());
        view.Receive([]);
        Assert.Contains("no crewmate is bound", view.Standby());
        view.Receive(Reading()[..32]);
        Assert.Contains("waiting for the crewmate", view.Standby());
    }

    [Fact]
    public void RepeatedStepsStillUpdateTheWorkAndDoNotAdvanceTheChart()
    {
        var inspect = Reading((Readout.Task, 11), (Readout.Phase, 1), (Readout.Goal, 27),
            (Readout.BrainSeconds, 20), (Readout.GiantFiberHz, 64));
        Assert.Equal(32, (int)Readout.Task);
        Assert.Equal(33, (int)Readout.Phase);
        Assert.Equal(inspect[..32], ReadoutSource.Legacy(inspect));
        Assert.Empty(ReadoutSource.Legacy([]));
        view.Receive(inspect);
        Assert.Equal("Inspect room", view.TaskName());
        Assert.Equal("navigating", view.Decides());
        Assert.Equal("Engine room", view.GoalName("Engine room"));
        view.Advance(0.6f);
        view.Receive(inspect);
        view.Advance(0.6f);
        view.Receive(Reading((Readout.Task, 2), (Readout.Phase, 3), (Readout.Goal, 29),
            (Readout.BrainSeconds, 20), (Readout.GiantFiberHz, 63)));
        Assert.True(view.HasBot);
        Assert.Equal("Put out fire", view.TaskName());
        Assert.Equal("working", view.Decides());
        Assert.Equal(29, view.Goal);
        Assert.Contains("awaiting step", view.Pace());
        Assert.Equal(0f, view.History(BrainView.HistoryLength - 2));
        Assert.Equal(63f, view.History(BrainView.HistoryLength - 1));
        view.Receive(Reading((Readout.BrainSeconds, 20.05f), (Readout.GiantFiberHz, 65)));
        Assert.DoesNotContain("awaiting step", view.Pace());
        Assert.Equal(63f, view.History(BrainView.HistoryLength - 2));
        Assert.Equal(65f, view.History(BrainView.HistoryLength - 1));
    }

    [Fact]
    public void DecodesEveryCrewTaskAndPhase()
    {
        string[] tasks = ["Reach safety", "Put out fire", "Seal leak", "Repair equipment", "Rescue crewmate",
            "Fight threat", "Operate equipment", "Follow", "Wait", "Fetch item", "Inspect room", "Visit crewmate",
            "Shut down reactor", "Check equipment", "Replace oxygen tank", "Find diving gear"];
        Assert.Equal(System.Enum.GetValues<CrewTask>().Length, tasks.Length);
        for (int i = 0; i < tasks.Length; ++i)
        {
            view.Receive(Reading((Readout.Task, i + 1)));
            Assert.Equal(tasks[i], view.TaskName());
        }

        string[] phases = ["looking for work", "navigating", "in reach", "working", "escaping", "muted", "loading memory",
            "blocked by memory load", "unable to act", "objective failed", "finished", "busy"];
        Assert.Equal(System.Enum.GetValues<CrewPhase>().Length, phases.Length);
        for (int i = 0; i < phases.Length; ++i)
        {
            view.Receive(Reading((Readout.Phase, i)));
            Assert.Equal(phases[i], view.Decides());
        }

        view.Receive(Reading((Readout.Task, 9), (Readout.Phase, 2)));
        Assert.Equal("holding position", view.Decides());
        Assert.Equal("ordered position", view.GoalName(null));
        view.Receive(Reading((Readout.Phase, 1), (Readout.Walk, -0.6f)));
        Assert.Equal("approaching left", view.Decides());
        view.Receive(Reading((Readout.Escape, 0.9f), (Readout.Muted, 1)));
        Assert.Equal("muted", view.Decides());
    }

    [Fact]
    public void LocatesUnnamedRoomsByDeckAndLandmarkOrRoomNumber()
    {
        Assert.Equal("Main deck, room #31", BrainView.RoomName(null, 42, 42, 42, 31));
        Assert.Equal("Upper deck by Pump", BrainView.RoomName("Pump", 78, 10, 100, 51));
        Assert.Equal("Lower deck, room #22", BrainView.RoomName("", 16, 10, 100, 22));
    }

    [Fact]
    public void ShowsMeasuredLearningAndFrameDelays()
    {
        view.Receive(Reading((Readout.Epoch, 4f), (Readout.BrainSeconds, 121.5f), (Readout.Speed, 0.8f), (Readout.WaitMs, 2.5f),
            (Readout.BehindMs, 33f), (Readout.Pairings, 41f), (Readout.ModifiedWeights, 99f), (Readout.Labile, 3.25f), (Readout.Stable, 1.5f)));

        Assert.True(view.HasMetrics);
        Assert.Equal("epoch 4  121.5 s  0.80x game", view.Pace());
        Assert.Equal("wait 2.50 ms  lag 33 ms", view.Delay());
        Assert.Equal("41 pairings  99 modified weights", view.Learning());
        Assert.Equal("labile 3.25  stable 1.50", view.Weights());
    }

    [Fact]
    public void ShowsRegionalCountsOnlyForCompleteRegionalReadings()
    {
        Assert.Equal(34, (int)Readout.RegionalActive);
        Assert.Equal(40, (int)Readout.Count);
        var reading = Reading((Readout.RegionalActive, 1), (Readout.RegionalSuspended, 2), (Readout.RegionalArchived, 3),
            (Readout.RegionalLoading, 4), (Readout.RegionalFailed, 5), (Readout.RegionalTotal, 15),
            (Readout.GiantFiberHz, 5), (Readout.Thrust, 1), (Readout.Walk, 1), (Readout.Pairings, 23));
        float[] legacy = ReadoutSource.Legacy(reading);
        Assert.Equal(reading[..32], legacy);
        Assert.Same(legacy, ReadoutSource.Legacy(legacy));
        view.Receive(legacy);
        Assert.True(view.HasBot);
        Assert.True(view.HasMetrics);
        Assert.False(view.HasRegions);
        Assert.Contains("waiting for the crewmate", view.Standby());
        Assert.Equal("approaches right", view.Decides());
        Assert.Equal("23 pairings  0 modified weights", view.Learning());

        float[] detailed = ReadoutSource.Legacy(reading, details: true);
        Assert.Equal(reading[..34], detailed);
        view.Receive(detailed);
        Assert.True(view.HasDetails);
        Assert.False(view.HasRegions);

        view.Receive(reading);
        Assert.True(view.HasBot);
        Assert.True(view.HasRegions);
        Assert.Equal("15 total  1 active  2 suspended", view.Regions());
        Assert.Equal("3 archived  4 loading  5 failed", view.Archives());
        Assert.Equal(0f, view.History(BrainView.HistoryLength - 2));

        view.Receive(reading[..32]);
        Assert.True(view.HasBot);
        Assert.False(view.HasRegions);
        Assert.Equal(0f, view[Readout.RegionalTotal]);
        view.Receive(reading[..37]);
        Assert.False(view.HasBot);
        Assert.False(view.HasRegions);
    }

    [Fact]
    public void ShowsRegionalCountsWithoutABoundCrewmateOnlyOnNewClients()
    {
        var regional = Reading((Readout.Bot, 0), (Readout.RegionalTotal, 9), (Readout.RegionalArchived, 9));
        Assert.Empty(ReadoutSource.Legacy(regional));
        view.Receive(Reading((Readout.GiantFiberHz, 28)));
        view.Receive(regional);
        Assert.False(view.HasBot);
        Assert.Equal("Regional brains  9 total  0 active  0 suspended\n9 archived  0 loading  0 failed", view.Standby());
        Assert.All(Enumerable.Range(0, BrainView.HistoryLength), i => Assert.Equal(0f, view.History(i)));
        view.Advance(1.1f);
        Assert.Contains("server went quiet", view.Standby());
    }

    [Fact]
    public void ReportsKernelBusyTimeAndAllocatedMemory()
    {
        view.Receive(Reading((Readout.Backend, 2f), (Readout.GpuBusy, 0.375f), (Readout.KernelMs, 6.25f),
            (Readout.SyncMs, 0.75f), (Readout.DeviceMiB, 184.5f)));
        Assert.Equal("HIP  37.5% busy  184.5 MiB allocated", view.Backend());
        Assert.Equal("kernel 6.25 ms  sync 0.75 ms", view.GpuTime());
    }

    [Theory]
    [InlineData(1, 0f, "CPU")]
    [InlineData(0, 0f, "unavailable")]
    [InlineData(4, -1f, "Metal 4  busy unavailable  16.0 MiB allocated")]
    [InlineData(2, -1f, "HIP  busy unavailable  16.0 MiB allocated")]
    [InlineData(2, 1.5f, "HIP  busy unavailable  16.0 MiB allocated")]
    public void InactiveGpuDoesNotClaimMeasuredUtilization(int backend, float busy, string expected)
    {
        view.Receive(Reading((Readout.Backend, backend), (Readout.GpuBusy, busy), (Readout.DeviceMiB, 16f)));
        Assert.Equal(expected, view.Backend());
        Assert.Equal("unavailable", view.GpuTime());
    }

    [Fact]
    public void MetalShowsElapsedTimeAndSyncIndependentlyOfBusy()
    {
        view.Receive(Reading((Readout.Backend, 4), (Readout.GpuBusy, 0.25f), (Readout.KernelMs, 3.25f),
            (Readout.SyncMs, 1.5f), (Readout.DeviceMiB, 300)));
        Assert.Equal("Metal 4  25.0% busy  300.0 MiB allocated", view.Backend());
        Assert.Equal("elapsed 3.25 ms  sync 1.50 ms", view.GpuTime());

        view.Receive(Reading((Readout.Backend, 4), (Readout.GpuBusy, -1), (Readout.KernelMs, 4), (Readout.SyncMs, 2)));
        Assert.Equal("elapsed 4.00 ms  sync 2.00 ms", view.GpuTime());
        view.Receive(Reading((Readout.Backend, 4), (Readout.GpuBusy, -1), (Readout.SyncMs, 2)));
        Assert.Equal("sync 2.00 ms", view.GpuTime());
        view.Receive(Reading((Readout.Backend, 1), (Readout.GpuBusy, 0.2f), (Readout.KernelMs, 4)));
        Assert.Equal("CPU", view.Backend());
        Assert.Equal("unavailable", view.GpuTime());
    }
}
