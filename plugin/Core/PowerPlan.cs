using System;

namespace FlyBrainTrauma;

public static class PowerPlan
{
    public const float Balanced = 52f;
    public const float Hot = 70f;
    private const float Reserve = 1.15f;
    private const float Trickle = 0.1f;
    private const float Steady = 0.5f;
    private const float Topped = 95f;

    public static float Heat(float fission, float fuel) => Math.Clamp(fission, 0f, Math.Clamp(fuel, 0f, 100f)) * Math.Max(fuel, 0f) / 50f;

    public static float Ceiling(float fuel) => Math.Min(100f, Heat(100f, fuel) * 2f / 3f);

    public static float Turbine(float demand, float fuel) => Math.Clamp(demand, 0f, Ceiling(fuel));

    public static float Fission(float turbine, float fuel) =>
        fuel <= 0f ? 0f : Math.Clamp((Balanced + turbine) * 50f / fuel, 0f, Math.Min(fuel, 100f));

    public static bool WantsRod(float demand, float fuel) => fuel <= 0f || demand > Ceiling(fuel) && Ceiling(fuel) < 100f;

    public static bool SparesRod(float demand, float fuel, float rod) => fuel > rod && Math.Min(demand * Reserve, 100f) <= Ceiling(fuel - rod);

    public static bool Settled(float temperature, float output, float demand, float fuel)
    {
        float goal = Turbine(demand, fuel);
        return temperature < Hot && output >= goal * 0.9f - 1f && output <= goal * 1.15f + 2f;
    }

    public static float? Charge(float demand, float fuel, float charge, float added) =>
        demand > Ceiling(fuel) ? Trickle : charge < Topped && (demand + added) * Reserve <= Ceiling(fuel) ? Steady : null;
}
