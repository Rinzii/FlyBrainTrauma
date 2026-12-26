using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class AbiCheckTests
{
    private static uint LayoutOf(RecordType type, out uint size, out uint alignment)
    {
        (size, alignment) = AbiCheck.ManagedLayout(type);

        return 0;
    }

    [Fact]
    public void PassesAgainstTheBuiltLibrary()
    {
        AbiReport report = AbiCheck.Run();
        Assert.True(report.Passed, report.Message);
        Assert.Contains("ABI 1", report.Message);
    }

    [Fact]
    public void RefusesAnotherAbiVersion()
    {
        AbiReport report = AbiCheck.Run(static () => 2, LayoutOf, static () => 7);
        Assert.False(report.Passed);
        Assert.Contains("ABI 2", report.Message);
    }

    [Fact]
    public void RefusesAnotherMemoryVersion()
    {
        AbiReport report = AbiCheck.Run(static () => AbiCheck.ExpectedAbiVersion, LayoutOf, static () => 7, static () => 99);
        Assert.False(report.Passed);
        Assert.Contains("memory format 99", report.Message);
    }

    [Fact]
    public void NamesTheRecordWhoseLayoutDiffers()
    {
        AbiReport report = AbiCheck.Run(static () => AbiCheck.ExpectedAbiVersion, static (RecordType type, out uint size, out uint alignment) =>
        {
            (size, alignment) = AbiCheck.ManagedLayout(type);
            if (type == RecordType.Command)
            {
                size += 8;
            }

            return 0;
        }, static () => 7);
        Assert.False(report.Passed);
        Assert.Contains(nameof(RecordType.Command), report.Message);
    }

    [Fact]
    public void RefusesARecordTheLibraryDoesNotKnow()
    {
        AbiReport report = AbiCheck.Run(static () => AbiCheck.ExpectedAbiVersion, static (RecordType _, out uint size, out uint alignment) =>
        {
            size      = 0;
            alignment = 0;

            return 1;
        }, static () => 7);
        Assert.False(report.Passed);
    }

    [Fact]
    public void ReportsALibraryThatDidNotLoad()
    {
        AbiReport report = AbiCheck.Run(static () => throw new DllNotFoundException("no such image"), LayoutOf, static () => 7);
        Assert.False(report.Passed);
        Assert.Contains("no such image", report.Message);
    }

    [Fact]
    public void CommandFieldsSitWhereTheHeaderPutsThem()
    {
        Assert.Equal(112, Unsafe.SizeOf<Command>());
        Assert.Equal(16, (int)Marshal.OffsetOf<Command>(nameof(Command.NeuralStep)));
        Assert.Equal(40, (int)Marshal.OffsetOf<Command>(nameof(Command.RoundEpoch)));
        Assert.Equal(48, (int)Marshal.OffsetOf<Command>(nameof(Command.Slot)));
        Assert.Equal(52, (int)Marshal.OffsetOf<Command>(nameof(Command.Flags)));
        Assert.Equal(56, (int)Marshal.OffsetOf<Command>(nameof(Command.Thrust)));
        Assert.Equal(64, (int)Marshal.OffsetOf<Command>(nameof(Command.Lc4Hz)));
        Assert.Equal(80, (int)Marshal.OffsetOf<Command>(nameof(Command.GiantFiberSpikes)));
        Assert.Equal(84, (int)Marshal.OffsetOf<Command>(nameof(Command.TurnSpikes)));
        Assert.Equal(100, (int)Marshal.OffsetOf<Command>(nameof(Command.SliceWallMs)));
        Assert.Equal(104, (int)Marshal.OffsetOf<Command>(nameof(Command.Approach)));
        Assert.Equal(108, (int)Marshal.OffsetOf<Command>(nameof(Command.ActHz)));
    }

    [Fact]
    public void ObservationAndConfigFieldsSitWhereTheHeaderPutsThem()
    {
        Assert.Equal(48, Unsafe.SizeOf<Observation>());
        Assert.Equal(20, (int)Marshal.OffsetOf<Observation>(nameof(Observation.Slot)));
        Assert.Equal(24, (int)Marshal.OffsetOf<Observation>(nameof(Observation.Values)));
        Assert.Equal(20, Unsafe.SizeOf<EngineConfig>());
        Assert.Equal(4, (int)Marshal.OffsetOf<EngineConfig>(nameof(EngineConfig.Backend)));
    }
}
