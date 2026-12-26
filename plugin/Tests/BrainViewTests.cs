using System.Linq;
using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class BrainViewTests
{
    private readonly BrainView view = new();

    private static float[] Reading(params (Readout Field, float Value)[] fields)
    {
        var values = new float[CrewStream.Width];
        values[(int)Readout.Bot] = 12f;
        values[(int)Signal.Steps] = 100f;
        foreach ((Readout field, float value) in fields)
        {
            values[(int)field] = value;
        }

        values[(int)Signal.StepLow] = System.MathF.Round(values[(int)Readout.BrainSeconds] * 2000f);
        return values;
    }

    [Fact]
    public void WaitsUntilTheServerAnswers()
    {
        Assert.False(view.HasServer);
        Assert.False(view.HasBot);
        Assert.Contains("waiting for the server", view.Standby());

        view.Receive(Reading((Readout.Bot, 0)));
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
        view.Receive(Reading((Readout.Bot, 0)));
        Assert.Contains("no crewmate is bound", view.Standby());
    }

    [Fact]
    public void RepeatedStepsStillUpdateTheWorkAndDoNotAdvanceTheChart()
    {
        var inspect = Reading((Readout.Task, 11), (Readout.Phase, 1), (Readout.Goal, 27),
            (Readout.BrainSeconds, 20), (Readout.GiantFiberHz, 64));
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
        Assert.Equal(64f, view.History(BrainView.HistoryLength - 1));
        view.Receive(Reading((Readout.BrainSeconds, 20.05f), (Readout.GiantFiberHz, 65)));
        Assert.DoesNotContain("awaiting step", view.Pace());
        Assert.Equal(64f, view.History(BrainView.HistoryLength - 2));
        Assert.Equal(65f, view.History(BrainView.HistoryLength - 1));
    }

    [Fact]
    public void CrewTasksKeepTheNumbersThatLearnedMemoriesUse()
    {
        string[] numbered = ["Safety", "Fire", "Leak", "Repair", "Rescue", "Combat", "Operate", "Follow", "Wait", "Fetch", "Inspect",
            "Socialize", "Shutdown", "Check", "Oxygen", "DivingGear", "Retreat", "Undress", "Tidy", "Defend", "Drain", "Reload",
            "Respond", "Errand", "Prune", "Pastime"];
        for (int i = 0; i < numbered.Length; ++i)
        {
            Assert.Equal(i, (int)System.Enum.Parse<CrewTask>(numbered[i]));
        }
    }

    [Fact]
    public void DecodesEveryCrewTaskAndPhase()
    {
        string[] tasks = ["Reach safety", "Put out fire", "Seal leak", "Repair equipment", "Rescue crewmate",
            "Fight threat", "Operate equipment", "Follow", "Wait", "Fetch item", "Inspect room", "Visit crewmate",
            "Shut down reactor", "Check equipment", "Replace oxygen tank", "Find diving gear", "Retreat", "Put diving suit away",
            "Tidy up", "Man turret", "Pump out water", "Load ammunition", "Answer a call", "Carry out order", "Burn back growth",
            "Off duty"];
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
    public void ShowsThePaceAndWeights()
    {
        view.Receive(Reading((Readout.Epoch, 4f), (Readout.BrainSeconds, 121.5f), (Readout.Speed, 0.8f), (Readout.Labile, 3.25f), (Readout.Stable, 1.5f)));
        Assert.Equal("epoch 4  121.5 s  0.80x game", view.Pace());
        Assert.Equal("labile 3.25  stable 1.50", view.Weights());
    }

    [Fact]
    public void ShowsRegionalCountsWithoutABoundCrewmate()
    {
        var regional = Reading((Readout.Bot, 0), (Readout.RegionalTotal, 9), (Readout.RegionalArchived, 9));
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
    [InlineData(5, -1f, "CUDA  busy unavailable  16.0 MiB allocated")]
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
