using System;

namespace FlyBrainTrauma;

public readonly record struct Prospect(int Kind, uint Place, float Worth, float Distance, float X, float Y, bool Skilled = false, bool Ordered = false);

public sealed class Foresight
{
    public const int Kinds = 32;
    public const int Considered = 8;
    public const float WalkSpeed = 2.5f;
    private const int Places = 32;
    private const int Dense = 4;
    private const int Width = Dense + Kinds + Places;
    private const int Active = Dense + 2;
    private const int Horizon = 3;
    private const float Fade = 45f;
    private const float LargestShift = 0.1f;
    private const float UpdatesPerSecond = 60f;

    private readonly float[] mean = new float[Width];
    private readonly float[] variance = new float[Width];
    private readonly float[] drawn = new float[Width];
    private readonly float[] pace = new float[Kinds];
    private readonly float[] doubt = new float[Kinds];
    private readonly Random random;
    private Prospect? pending;
    private ulong started;
    private float expected;
    private float average = 0.5f;
    private float residual;
    private float spread;

    public Foresight(ulong seed)
    {
        random = new Random(unchecked((int)(seed ^ (seed >> 32))));
        mean[0] = 0.8f;
        Array.Fill(variance, 0.3f);
        Array.Fill(pace, CcMath.Log(8f));
        Array.Fill(doubt, 1f);
        Imagine();
    }

    public int Outcomes { get; private set; }
    public float Trust => Outcomes < 5 || spread <= 0f ? 0f : Math.Clamp(1f - residual / spread, 0f, 1f) * MathF.Min(1f, Outcomes / 15f);

    public void Begin(in Prospect prospect, ulong update)
    {
        pending = prospect;
        started = update;
        expected = Chance(prospect) * Discount(prospect.Distance / WalkSpeed + Seconds(prospect.Kind));
    }

    public void Abandon() => pending = null;

    public void Finish(bool succeeded, ulong update, bool learn = true)
    {
        if (pending is not { } prospect)
        {
            return;
        }

        pending = null;
        if (!learn)
        {
            return;
        }

        float seconds = (update - started) / UpdatesPerSecond;
        float returned = succeeded ? Discount(seconds) : 0f;
        float rate = MathF.Max(1f / (Outcomes + 1), 0.05f);
        residual += rate * (Square(returned - expected) - residual);
        spread += rate * (Square(returned - average) - spread);
        average += rate * (returned - average);
        ++Outcomes;

        Learn(prospect, succeeded ? 1f : -1f);
        if (succeeded)
        {
            float observed = CcMath.Log(MathF.Max(0.5f, seconds - prospect.Distance / WalkSpeed));
            float gain = doubt[prospect.Kind] / (doubt[prospect.Kind] + 0.5f);
            pace[prospect.Kind] += gain * (observed - pace[prospect.Kind]);
            doubt[prospect.Kind] = MathF.Max(0.02f, doubt[prospect.Kind] * (1f - gain));
        }

        Imagine();
    }

    public float Chance(in Prospect prospect)
    {
        Span<int> index = stackalloc int[Active];
        Span<float> value = stackalloc float[Active];
        Describe(prospect, index, value);

        float total = 0f;
        float uncertainty = 1f;
        for (int i = 0; i < Active; ++i)
        {
            total += mean[index[i]] * value[i];
            uncertainty += variance[index[i]] * value[i] * value[i];
        }

        return Normal(total / CcMath.Sqrt(uncertainty));
    }

    public float Seconds(int kind) => CcMath.Exp(pace[kind]);

    public void Advise(ReadOnlySpan<Prospect> prospects, Span<float> shifts)
    {
        shifts.Clear();
        int count = Math.Min(prospects.Length, Considered);
        float trust = Trust;
        if (count < 2 || trust <= 0f)
        {
            return;
        }

        Span<float> gains = stackalloc float[Considered];
        Span<float> values = stackalloc float[Considered];
        for (int i = 0; i < count; ++i)
        {
            gains[i] = prospects[i].Worth * Imagined(prospects[i]);
        }

        float typical = 0f;
        for (int i = 0; i < count; ++i)
        {
            values[i] = Follow(prospects[..count], gains, i, prospects[i].Distance / WalkSpeed, 0u, Horizon);
            typical += values[i] / count;
        }

        for (int i = 0; i < count; ++i)
        {
            shifts[i] = trust * Math.Clamp(values[i] - typical, -LargestShift, LargestShift);
        }
    }

    private float Follow(ReadOnlySpan<Prospect> prospects, ReadOnlySpan<float> gains, int step, float arrival, uint visited, int depth)
    {
        float finished = arrival + Seconds(prospects[step].Kind);
        float value = gains[step] * Discount(finished);
        visited |= 1u << step;
        if (depth <= 1)
        {
            return value;
        }

        float best = 0f;
        for (int next = 0; next < prospects.Length; ++next)
        {
            if ((visited & (1u << next)) == 0)
            {
                float travel = CcMath.Sqrt(Square(prospects[next].X - prospects[step].X) + Square(prospects[next].Y - prospects[step].Y)) / WalkSpeed;
                best = MathF.Max(best, Follow(prospects, gains, next, finished + travel, visited, depth - 1));
            }
        }

        return value + best;
    }

    private float Imagined(in Prospect prospect)
    {
        Span<int> index = stackalloc int[Active];
        Span<float> value = stackalloc float[Active];
        Describe(prospect, index, value);

        float total = 0f;
        for (int i = 0; i < Active; ++i)
        {
            total += drawn[index[i]] * value[i];
        }

        return Normal(total);
    }

    private void Imagine()
    {
        for (int i = 0; i < Width; ++i)
        {
            float radius = CcMath.Sqrt(-2f * CcMath.Log(1f - random.NextSingle()));
            drawn[i] = mean[i] + CcMath.Sqrt(variance[i]) * radius * CcMath.Cos(2f * MathF.PI * random.NextSingle());
        }
    }

    private void Learn(in Prospect prospect, float outcome)
    {
        Span<int> index = stackalloc int[Active];
        Span<float> value = stackalloc float[Active];
        Describe(prospect, index, value);

        float total = 0f;
        float uncertainty = 1f;
        for (int i = 0; i < Active; ++i)
        {
            total += mean[index[i]] * value[i];
            uncertainty += variance[index[i]] * value[i] * value[i];
        }

        float scale = CcMath.Sqrt(uncertainty);
        float margin = outcome * total / scale;
        float surprise = margin < -5f ? -margin : Density(margin) / Normal(margin);
        float certainty = Math.Clamp(surprise * (surprise + margin), 0f, 1f);
        for (int i = 0; i < Active; ++i)
        {
            ref float belief = ref variance[index[i]];
            mean[index[i]] += outcome * value[i] * belief / scale * surprise;
            belief = MathF.Max(0.01f, belief * (1f - value[i] * value[i] * belief / uncertainty * certainty));
        }
    }

    private static void Describe(in Prospect prospect, Span<int> index, Span<float> value)
    {
        for (int i = 0; i < Dense; ++i)
        {
            index[i] = i;
        }

        value[0] = 1f;
        value[1] = MathF.Min(prospect.Distance / 30f, 2f);
        value[2] = prospect.Skilled ? 1f : 0f;
        value[3] = prospect.Ordered ? 1f : 0f;
        index[Dense] = Dense + prospect.Kind;
        value[Dense] = 1f;
        index[Dense + 1] = Dense + Kinds + (int)(prospect.Place * 0x9e3779b9u >> 27);
        value[Dense + 1] = 1f;
    }

    internal static float Normal(float x)
    {
        float t = 1f / (1f + 0.2316419f * MathF.Abs(x));
        float tail = Density(x) * t * (0.319381530f + t * (-0.356563782f + t * (1.781477937f + t * (-1.821255978f + t * 1.330274429f))));
        return x >= 0f ? 1f - tail : tail;
    }

    private static float Density(float x) => 0.3989423f * CcMath.Exp(-0.5f * x * x);

    private static float Discount(float seconds) => CcMath.Exp(-seconds / Fade);

    private static float Square(float x) => x * x;
}
