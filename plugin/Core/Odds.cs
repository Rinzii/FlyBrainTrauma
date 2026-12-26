using System;

namespace FlyBrainTrauma;

public static class Odds
{
    public const float Even = 0.5f;
    public const float Slim = 0.25f;
    public const float PatienceSeconds = 25f;
    private const float BareHands = 15f;
    private const float FinestWeapon = 80f;
    private const float WeaponWorth = 2f;
    private const float Training = 1.5f;

    public static float Might(float health, float weapon, bool fighter) =>
        Math.Clamp(health, 0f, 1f) * (BareHands + WeaponWorth * Math.Clamp(weapon, 0f, FinestWeapon)) * (fighter ? Training : 1f);

    public static float Share(float ours, float theirs) => theirs <= 0f ? 1f : Math.Max(0f, ours) / (Math.Max(0f, ours) + theirs);

    public static float Resolve(float odds, bool armed, bool fighter) =>
        Math.Min(0.95f, (fighter ? 0.65f : 0.45f) + (armed ? 0.1f : 0f) + 0.3f * Math.Clamp(odds, 0f, 1f));

    public static bool Strike(float odds, bool everyone, float waited) =>
        odds >= Even || everyone && odds >= Slim && waited >= PatienceSeconds;
}
