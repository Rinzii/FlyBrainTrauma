using System;
using System.Linq;
using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class CrewViewTests
{
    private readonly CrewViews crew = new();

    private static float[] Samples(int step, params int[] bots)
    {
        var values = new float[CrewStream.Width * bots.Length];

        for (int i = 0; i < bots.Length; ++i)
        {
            var row = values.AsSpan(i * CrewStream.Width);
            row[(int)Readout.Bot] = bots[i];
            row[(int)Signal.StepHigh] = step / CrewStream.StepRadix;
            row[(int)Signal.StepLow] = step % CrewStream.StepRadix;
            row[(int)Signal.Steps] = 100;
            row[(int)Signal.Spikes] = bots[i] * 50;
            row[(int)Readout.GiantFiberHz] = bots[i] * 10;
        }

        return values;
    }

    [Fact]
    public void RosterChangesKeepTheRightGraphsEvenWhenTheLastRowMovesFirst()
    {
        Assert.True(crew.Receive(3, 0, 5, 2, Samples(100, 1, 2, 3, 4)));
        Assert.True(crew.Receive(3, 4, 5, 2, Samples(100, 5)));
        var last = crew[4];
        var second = crew[1];
        Assert.True(crew.Receive(6, 0, 4, 2, Samples(200, 9, 5, 2, 1)));
        Assert.Same(last, crew[1]);
        Assert.Same(second, crew[2]);
        Assert.Equal(2, crew[3].Samples);
        Assert.Equal(1, crew[0].Samples);
        Assert.Equal(5000f, crew[1].Activity(98));
        Assert.Equal(2000f, crew[2].Activity(99));
        Assert.Equal(50f, crew[1].History(99));
        Assert.Equal(4, crew.Count);
        Assert.False(crew[4].HasBot);

        var empty = new float[CrewStream.Width];
        empty[(int)Readout.RegionalTotal] = 9;
        Assert.True(crew.Receive(9, 0, 0, 0, empty));
        Assert.Equal(0, crew.Count);
        Assert.False(last.HasBot);
        Assert.Contains("9 total", crew[0].Standby());
        Assert.False(crew.Receive(12, 0, 0, 0, Samples(300, 1)));
        Assert.True(crew.Receive(12, 0, 1, 1, Samples(300, 1)));
        Assert.True(crew[0].HasBot);
    }

    [Fact]
    public void RejectsDuplicateRowsOldFramesAndTruncatedPackets()
    {
        Assert.True(crew.Receive(20, 4, 5, 1, Samples(100, 5)));
        Assert.False(crew.Receive(19, 0, 5, 1, Samples(100, 1, 2, 3, 4)));
        Assert.False(crew.Receive(20, 4, 5, 1, Samples(100, 5)));
        Assert.False(crew.Receive(20, 0, 5, 1, Samples(100, 1, 2, 3, 5)));
        Assert.False(crew.Receive(20, 0, 5, 1, Samples(100, 1, 2, 2, 4)));
        Assert.False(crew.Receive(20, 0, 5, 1, Samples(100, 1, 2, 3, 0)));
        Assert.False(crew.Receive(20, 0, 5, 1, Samples(100, 1, 2, 3)));
        Assert.False(crew.Receive(20, 0, 5, 2, Samples(100, 1, 2, 3, 4)));
        Assert.True(crew.Receive(20, 0, 5, 1, Samples(100, 1, 2, 3, 4)));

        crew.Advance(1.5f);
        Assert.True(crew[0].IsStale);
        Assert.True(crew.Receive(3, 0, 1, 1, Samples(100, 1)));
        Assert.Equal(1, crew[0].Samples);
        Assert.False(crew[0].IsStale);
    }

    [Fact]
    public void NoNewStepIsNotNeuralSilence()
    {
        int step = CrewStream.StepRadix - 10;
        Assert.True(crew.Receive(3, 0, 1, 2, Samples(step, 2)));
        var row = Samples(step, 2);
        row[(int)Signal.Steps] = 0;
        row[(int)Signal.Spikes] = 0;

        for (uint frame = 6; frame < 90; frame += 3)
        {
            crew.Advance(0.05f);
            Assert.True(crew.Receive(frame, 0, 1, 2, row));
        }

        Assert.True(crew[0].Waiting);
        Assert.False(crew[0].IsStale);
        Assert.Equal(1, crew[0].Samples);
        Assert.Equal(2000f, crew[0].RatePeak);

        row = Samples(step + 100, 2);
        row[(int)Signal.Spikes] = 0;
        Assert.True(crew.Receive(90, 0, 1, 2, row));
        Assert.False(crew[0].Waiting);
        Assert.Equal(2, crew[0].Samples);
        Assert.False(crew[0].Gap(99));
        Assert.Equal(0f, crew[0].Rate);
        Assert.Equal((ulong)step + 100, crew[0].Step);

        Assert.True(crew.Receive(96, 0, 1, 2, Samples(step + 300, 2)));
        Assert.True(crew[0].Gap(99));
        row[(int)Readout.Epoch] = 2;
        Assert.True(crew.Receive(99, 0, 1, 2, row));
        Assert.Equal(1, crew[0].Samples);
        Assert.False(crew[0].Gap(99));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(17)]
    [InlineData(128)]
    [InlineData(511)]
    [InlineData(512)]
    public void PagesCoverEachBrainExactlyOnce(int total)
    {
        int visited = 0;

        for (int page = 0; page < crew.Pages; ++page)
        {
            int first = CrewStream.Start(page, total);
            int count = Math.Min(CrewStream.PageSize, total - first);

            for (int offset = 0; offset < count; offset += CrewStream.PerPacket)
            {
                int[] bots = Enumerable.Range(first + offset + 1, Math.Min(CrewStream.PerPacket, count - offset)).ToArray();
                Assert.True(crew.Receive((uint)page + 1, first + offset, total, 1, Samples(100, bots)));
            }

            Assert.Equal(count, crew.Count);

            for (int index = 0; index < crew.Count; ++index)
            {
                Assert.Equal(++visited, crew[index].Bot);
            }
        }

        Assert.Equal(total, visited);
        Assert.Equal(CrewStream.Start(crew.Pages - 1, total), CrewStream.Start(9999, total));
    }

    [Theory]
    [InlineData(1280, 720, 1)]
    [InlineData(1920, 1080, 1.25f)]
    [InlineData(2820, 1838, 2)]
    public void EveryVisibleCardFitsTheScreen(float width, float height, float scale)
    {
        for (int count = 1; count <= CrewStream.PageSize; ++count)
        {
            var grid = CrewGrid.Fit(count, width, height, scale, 20 * scale, false);

            for (int i = 0; i < count; ++i)
            {
                var (x, y) = grid.Position(i);
                Assert.InRange(x, 0, width - grid.Width);
                Assert.InRange(y, 0, height - grid.Height);

                for (int j = 0; j < i; ++j)
                {
                    var (a, b) = grid.Position(j);
                    Assert.True(Math.Abs(x - a) >= grid.Width || Math.Abs(y - b) >= grid.Height);
                }
            }
        }
    }
}
