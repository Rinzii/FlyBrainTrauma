using System;

namespace FlyBrainTrauma;

public enum Motive
{
    Obey,
    Duty,
    Help,
    Fight,
    Flee,
    Chore,
    Explore,
    Company,
    Leisure,
    Rest,
}

public readonly record struct Savor(float Novelty = 0f, float Vivid = 0f, float Rest = 0f, float Food = 0f, float Company = 0f, float Relief = 0f);

public sealed class Drives
{
    private const float CalmSeconds = 12f;
    private const float TireSeconds = 300f;
    private const float RoveSeconds = 240f;
    private const float RestSeconds = 120f;
    private const float LonelySeconds = 180f;
    private const float BoredSeconds = 90f;
    private const float AbsorbedSeconds = 30f;
    private const float HungrySeconds = 1500f;
    private const float ThrillSeconds = 40f;
    private const float CompanySeconds = 60f;
    private const float SleepSeconds = 60f;
    private const float Discovery = 0.25f;
    private const float Echo = 0.5f;

    public Drives(ulong seed)
    {
        var random = new Random(unchecked((int)(seed ^ (seed >> 32) ^ 0x5bd1e995)));
        Boldness = random.NextSingle();
        Curiosity = random.NextSingle();
        Warmth = random.NextSingle();
        Diligence = random.NextSingle();
    }

    public float Boldness { get; }
    public float Curiosity { get; }
    public float Warmth { get; }
    public float Diligence { get; }
    public float Alarm { get; private set; }
    public float Fatigue { get; private set; }
    public float Solitude { get; private set; }
    public float Boredom { get; private set; }
    public float Hunger { get; private set; }
    public float Craving { get; private set; }
    public float Unease => Fatigue + Solitude + Boredom + Hunger + Craving;

    public static float Dread(float health, bool fighter, float odds)
    {
        float injury = 1f - Math.Clamp(health, 0f, 1f);
        float dread = (fighter ? 0.2f : 0.35f) + 0.4f * injury + 2f * MathF.Max(0f, injury - 0.5f);
        return MathF.Min(1f, dread + 0.5f * MathF.Max(0f, Odds.Even - odds));
    }

    public void Frighten(float shock) => Alarm = MathF.Max(Alarm, Math.Clamp(shock * (1.3f - 0.6f * Boldness), 0f, 1f));

    public void Overhear(float alarm) => Frighten(alarm * Echo);

    public void Crave(float level) => Craving = float.IsFinite(level) ? Math.Clamp(level, 0f, 1f) : 0f;

    public void Discover(float novelty) => Boredom = MathF.Max(0f, Boredom - Discovery * novelty);

    public float Staleness(in Savor savor, float seconds)
    {
        float fresh = Thrill(savor, seconds);
        return MathF.Min(Boredom, fresh) - MathF.Min(Boredom, savor.Novelty * fresh);
    }

    public float Enjoy(in Savor savor, float seconds)
    {
        float before = Unease;
        Boredom = MathF.Max(0f, Boredom - savor.Novelty * Thrill(savor, seconds));
        Solitude = MathF.Max(0f, Solitude - savor.Company * (0.75f + 0.5f * Warmth) * seconds / CompanySeconds);
        Fatigue = MathF.Max(0f, Fatigue - savor.Rest * seconds / SleepSeconds);
        Hunger = MathF.Max(0f, Hunger - savor.Food * seconds);
        Craving = MathF.Max(0f, Craving - savor.Relief * seconds);
        return before - Unease;
    }

    private float Thrill(in Savor savor, float seconds) => savor.Vivid * (0.75f + 0.5f * Curiosity) * seconds / ThrillSeconds;

    public void Pass(float seconds, bool working, bool accompanied, bool roving = false)
    {
        Alarm *= CcMath.Exp(-seconds / CalmSeconds);
        Fatigue = Math.Clamp(Fatigue + (working ? seconds / TireSeconds : roving ? seconds * (1.5f - Diligence) / RoveSeconds : -seconds / RestSeconds), 0f, 1f);
        Solitude = Math.Clamp(Solitude + (accompanied ? -seconds / RestSeconds : seconds / LonelySeconds), 0f, 1f);
        Boredom = Math.Clamp(Boredom + (working ? -seconds / AbsorbedSeconds : seconds / BoredSeconds), 0f, 1f);
        Hunger = MathF.Min(1f, Hunger + seconds / HungrySeconds);
    }

    public float Weigh(Motive motive)
    {
        float weight = motive switch
        {
            Motive.Duty => 1f + 0.1f * (Diligence - 0.5f) - 0.1f * Fatigue,
            Motive.Help => 1f + 0.2f * (Warmth - 0.5f),
            Motive.Fight => 1f + 0.3f * (Boldness - 0.5f) - 0.4f * Alarm * (1f - Boldness),
            Motive.Flee => 1f - 0.2f * (Boldness - 0.5f) + 0.3f * Alarm,
            Motive.Chore => 1f + 0.3f * (Diligence - 0.5f) - 0.3f * Fatigue + 0.1f * Boredom,
            Motive.Explore => 1f + 0.3f * (Curiosity - 0.5f) + 0.25f * Boredom - 0.3f * Alarm - 0.5f * Fatigue,
            Motive.Company => 1f + 0.3f * (Warmth - 0.5f) + 0.3f * Solitude + 0.2f * Alarm,
            Motive.Leisure => 1f + 0.35f * MathF.Max(MathF.Max(Boredom, Solitude), MathF.Max(MathF.Max(Fatigue, Hunger), Craving)) - 0.3f * Alarm,
            Motive.Rest => 1f + 0.6f * (0.5f - Diligence) + 0.6f * Fatigue - 0.3f * Alarm,
            _ => 1f
        };

        return Math.Clamp(weight, 0.5f, 1.5f);
    }
}
