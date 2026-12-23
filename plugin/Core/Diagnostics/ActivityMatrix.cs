using System;
using System.Diagnostics;
using System.Threading.Tasks;

namespace FlyBrainTrauma;

internal sealed record MatrixFrame(ulong Start, ulong End, uint Missed, uint Backend, float Milliseconds,
    ushort Varying, float MeanAbsolute, long[] BodyIds, ushort[] Indices, float[] Rates, float[] Coefficients);

internal sealed class ActivityMatrix : IDisposable
{
    internal const int Cells = 512;
    internal const int Window = 120;
    private const int Refresh = 30;
    private const int Shown = 10;

    private readonly uint[] counts = new uint[Cells];
    private readonly float[] readings = new float[Cells * Window];
    private readonly float[] working = new float[Cells * Window];
    private readonly float[] matrix = new float[Cells * Cells];
    private readonly uint[] lengths = new uint[Window];
    private BrainBatch.KenyonProbe? probe;
    private BrainBatch.Slot? watching;
    private Task<MatrixFrame>? analysis;
    private uint epoch;
    private ulong end;
    private uint duration;
    private uint missed;
    private int position;
    private int filled;
    private int sinceRefresh;
    private bool discard;

    public bool Idle => probe == null && analysis == null;

    public MatrixFrame? Poll(BrainBatch.Slot? brain, uint generation, uint backend)
    {
        if (watching != brain || epoch != generation)
        {
            Stop();
            watching = brain;
            epoch = generation;
        }

        MatrixFrame? ready = null;
        if (analysis is { IsCompleted: true } task)
        {
            analysis = null;
            var frame = task.GetAwaiter().GetResult();
            if (!discard)
            {
                ready = frame;
            }
        }

        probe ??= brain?.ObserveKenyon();
        if (probe == null)
        {
            return null;
        }

        for (int i = 0; i < 16 && probe.TryRead(counts, out var step, out var steps, out var lost); ++i)
        {
            if (filled > 0 && step != end + steps)
            {
                ClearWindow();
                ready = null;
            }

            duration += steps;
            if (filled == Window)
            {
                duration -= lengths[position];
            }
            else
            {
                ++filled;
            }

            for (int cell = 0; cell < Cells; ++cell)
            {
                readings[cell * Window + position] = counts[cell];
            }

            lengths[position] = steps;
            end = step;
            missed = lost;
            position = (position + 1) % Window;
            ++sinceRefresh;
        }

        if (probe.Ended)
        {
            Stop();
            return null;
        }

        if (filled == Window && sinceRefresh >= Refresh && analysis == null)
        {
            StartAnalysis(backend, probe.BodyIds, end, duration, missed);
        }

        return ready;
    }

    private void StartAnalysis(uint backend, long[] ids, ulong step, uint steps, uint missed)
    {
        readings.CopyTo(working, 0);
        sinceRefresh = 0;
        discard = false;
        analysis = Task.Run(() => Analyze(backend, ids, step, steps, missed, working, matrix));
    }

    internal static MatrixFrame Analyze(uint backend, long[] ids, ulong step, uint steps, uint missed, float[] samples, float[] products)
    {
        long started = Stopwatch.GetTimestamp();
        uint used = BrainBatch.Correlate(backend, samples, Cells, products);
        Span<ushort> busiest = stackalloc ushort[Shown];
        Span<float> spikes = stackalloc float[Shown];
        double sum = 0;
        int pairs = 0;
        ushort varying = 0;
        for (ushort cell = 0; cell < Cells; ++cell)
        {
            int row = cell * Cells;
            if (!float.IsFinite(products[row + cell]))
            {
                continue;
            }

            for (int other = 0; other < cell; ++other)
            {
                float r = products[row + other];
                if (float.IsFinite(r))
                {
                    sum += Math.Abs(r);
                    ++pairs;
                }
            }

            float total = 0;
            foreach (float count in samples.AsSpan(cell * Window, Window))
            {
                total += count;
            }

            int rank = Math.Min((int)varying, Shown);
            while (rank > 0 && total > spikes[rank - 1])
            {
                if (rank < Shown)
                {
                    spikes[rank] = spikes[rank - 1];
                    busiest[rank] = busiest[rank - 1];
                }

                --rank;
            }

            if (rank < Shown)
            {
                spikes[rank] = total;
                busiest[rank] = cell;
            }

            ++varying;
        }

        int size = Math.Min((int)varying, Shown);
        var bodyIds = new long[size];
        var rates = new float[size];
        var coefficients = new float[size * size];
        for (int i = 0; i < size; ++i)
        {
            bodyIds[i] = ids[busiest[i]];
            rates[i] = spikes[i] * BrainBatch.StepsPerSecond / steps;

            for (int j = 0; j < size; ++j)
            {
                coefficients[i * size + j] = products[busiest[i] * Cells + busiest[j]];
            }
        }

        float ms = (float)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        return new MatrixFrame(step - steps, step, missed, used, ms, varying, pairs == 0 ? 0 : (float)(sum / pairs),
            bodyIds, busiest[..size].ToArray(), rates, coefficients);
    }

    private void ClearWindow()
    {
        filled = position = sinceRefresh = 0;
        duration = 0;
        discard = true;
    }

    private void Stop()
    {
        probe?.Dispose();
        probe = null;
        watching = null;
        ClearWindow();
    }

    public void Dispose()
    {
        Stop();
        analysis?.GetAwaiter().GetResult();
        analysis = null;
    }
}
