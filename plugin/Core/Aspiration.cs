using System;

namespace FlyBrainTrauma;

public readonly record struct Aspiration(string Kind, string About, int Reached, int Goal)
{
    public const string Skill = "skill";
    public const string Friend = "friend";
    private const int Stride = 10;
    private const int Visits = 8;
    private const int Mastery = 100;
    private const float Devotion = 0.12f;

    public bool Met => Reached >= Goal;
    public bool Reachable => Kind is Skill or Friend && Reached >= 0 && Goal <= Mastery && !Met;

    public static Aspiration? Master(string skill, float level) =>
        level < Mastery ? new Aspiration(Skill, skill, (int)level, Math.Min(((int)level / Stride + 1) * Stride, Mastery)) : null;

    public static Aspiration Befriend(string name) => new(Friend, name, 0, Visits);

    public static float Pull(float alarm) => 1f + Devotion * (1f - Math.Clamp(alarm, 0f, 1f));
}
