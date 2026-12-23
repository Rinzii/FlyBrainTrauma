using System;
using System.Linq;
using System.Threading;
using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class ActivityMatrixTests
{
    [Fact]
    public void CorrelatesCountsWithoutInventingRatesForSilentCells()
    {
        float[] counts = [1, 0, 1, 0, 3, 0, 3, 0, 0, 1, 0, 1, 0, 0, 0, 0];
        float[] products = new float[16];
        Assert.Equal(DeviceReading.Cpu, BrainBatch.Correlate(DeviceReading.Cpu, counts, 4, products));
        Assert.Equal(1f, products[1], 5);
        Assert.Equal(-1f, products[2], 5);
        Assert.True(float.IsNaN(products[3]));
        Assert.True(float.IsNaN(products[15]));
        Assert.Throws<ArgumentException>(() => BrainBatch.Correlate(1, counts, 3, products));
        Assert.Throws<ArgumentException>(() => BrainBatch.Correlate(1, counts, 4, new float[15]));
    }

    [Fact]
    public void MatrixUsesTheMeasuredWindowAndRanksOnlyVaryingCells()
    {
        const int cells = ActivityMatrix.Cells;
        const int samples = ActivityMatrix.Window;
        var counts = new float[cells * samples];
        var ids = Enumerable.Range(10000, cells).Select(i => (long)i).ToArray();
        for (int i = 0; i < 18; ++i)
        {
            counts[i * samples] = i + 1;
        }

        var products = new float[cells * cells];
        var frame = ActivityMatrix.Analyze(DeviceReading.Cpu, ids, 9000, 4000, 7, counts, products);
        Assert.Equal(5000ul, frame.Start);
        Assert.Equal(9000ul, frame.End);
        Assert.Equal(7u, frame.Missed);
        Assert.Equal(18, frame.Varying);
        Assert.Equal(10, frame.Indices.Length);
        Assert.Equal(17, frame.Indices[0]);
        Assert.Equal(ids[8], frame.BodyIds[9]);
        Assert.Equal(9f, frame.Rates[0]);
        Assert.Equal(1f, frame.MeanAbsolute, 5);
        Assert.All(frame.Coefficients, r => Assert.Equal(1f, r, 5));
    }

    [Fact]
    [Trait("Data", "Graph")]
    public void ObservingDoesNotChangeActivityAndSwitchesAndResetsDiscardPendingMatrices()
    {
        using var batch = BrainBatch.Load(Environment.GetEnvironmentVariable("FBT_GRAPH")!);
        using var first = batch.StartBrain(741);
        using var second = batch.StartBrain(741);
        using var matrix = new ActivityMatrix();
        Assert.Null(matrix.Poll(first, 1, 1));
        using var control = second.ObserveKenyon()!;
        Assert.Equal(512, control.BodyIds.Distinct().Count());

        void Submit()
        {
            batch.Submit(1);
            Assert.True(SpinWait.SpinUntil(() =>
            {
                batch.Poll();
                return first.Latest != null && second.Latest != null;
            }, 5000));
        }

        uint[] counts = new uint[512];
        for (int i = 0; i < ActivityMatrix.Window; ++i)
        {
            Submit();
            Assert.True(control.TryRead(counts, out _, out _, out var missed));
            Assert.Equal(0u, missed);
            Assert.Null(matrix.Poll(first, 1, 1));
        }

        MatrixFrame? frame = null;
        Assert.True(SpinWait.SpinUntil(() => (frame = matrix.Poll(first, 1, 1)) != null, 5000));
        Assert.Equal(4000ul, frame!.End - frame.Start);
        Assert.Equal(0u, frame.Missed);
        using var left = first.Snapshot(false);
        using var right = second.Snapshot(false);
        Assert.True(left.Capture().AsSpan().SequenceEqual(right.Capture()));

        for (int i = 0; i < 30; ++i)
        {
            Submit();
            Assert.Null(matrix.Poll(first, 1, 1));
        }

        first.Reset();
        Assert.Null(matrix.Poll(first, 2, 1));
        Assert.Null(matrix.Poll(second, 1, 1));
        Assert.False(control.TryRead(counts, out _, out _, out _));
        Assert.True(control.Ended);
        Assert.True(SpinWait.SpinUntil(() =>
        {
            Assert.Null(matrix.Poll(null, 0, 0));
            return matrix.Idle;
        }, 5000));
    }
}
