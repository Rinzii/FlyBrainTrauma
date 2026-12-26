using System;

namespace FlyBrainTrauma;

public sealed class Regard
{
    public const float SliceSeconds = 4f;
    private const float Adapt = 0.1f;
    private const float Telling = 0.02f;
    private ulong subject;
    private float owed;

    public float Usual { get; private set; }

    public (uint Reward, uint Punishment) Weigh(ulong act, float relief, float seconds)
    {
        if (seconds <= 0f)
        {
            return default;
        }

        if (act != subject)
        {
            subject = act;
            owed = 0f;
        }

        owed += relief - Usual * seconds;
        Usual += Adapt * MathF.Min(1f, seconds / SliceSeconds) * (relief / seconds - Usual);
        if (MathF.Abs(owed) < Telling)
        {
            return default;
        }

        bool better = owed > 0f;
        owed = 0f;

        return better ? (2u, 0u) : (0u, 2u);
    }
}
