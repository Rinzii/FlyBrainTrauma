using System;

namespace FlyBrainTrauma;

public static class Thrift
{
    private const float Longing = 1.25f;
    private const float Sting = 0.5f;
    private const float Fickle = 0.5f;

    public static float Buy(int price, int purse, int saving = 0)
    {
        if (price > purse)
        {
            return 0f;
        }

        float left = 1f - Sting * price / Math.Max(purse, 1);
        return saving <= 0 ? left : left * (1f - (float)(Math.Min(saving, purse) - Math.Min(saving, purse - price)) / saving);
    }

    public static float Fulfill(int price, int purse) => price <= purse ? Longing : 0f;

    public static float Want(int price, int purse, int times, bool wishing)
    {
        if (price <= purse || times < Hopes.Familiar)
        {
            return 0f;
        }

        float near = 1f - 0.5f * Sting * (1f - (float)purse / price);
        float known = MathF.Min(1f, 0.7f + 0.1f * times);
        return near * known * (wishing ? Fickle : 1f);
    }
}
