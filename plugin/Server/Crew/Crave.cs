using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace FlyBrainTrauma;

internal static class Crave
{
    private const double SurveySeconds = 5;
    private const float Itch = 0.1f;
    private const float Cure = 0.5f;
    private const float Healthy = 0.6f;
    private const int Choices = 3;
    private static readonly List<Item> stash = new();
    private static List<(AfflictionPrefab Habit, AfflictionPrefab Ache)>? vices;
    private static double surveyed = double.NaN;

    private static List<(AfflictionPrefab Habit, AfflictionPrefab Ache)> Vices => vices ??= AfflictionPrefab.Prefabs
        .SelectMany(static habit => habit.Effects.SelectMany(static effect => effect.StatusEffects).SelectMany(static effect => effect.Afflictions)
            .Select(ache => (Habit: habit, Ache: ache.Prefab))).Distinct()
        .Where(static vice => ItemPrefab.Prefabs.Any(item => Dose.Of(item) is var dose && dose.Feeds(vice.Habit) && dose.Eases(vice.Ache) > 0f)).ToList();

    public static float Level(Character bot)
    {
        float worst = 0f;
        foreach (var (_, ache) in Vices)
        {
            worst = MathF.Max(worst, Pain(bot, ache));
        }

        return worst;
    }

    public static void Offer(AICharacter bot, FlyCrewController crew, List<CrewGoal> goals)
    {
        float craving = Level(bot);
        if (craving < Itch || bot.InWater)
        {
            return;
        }

        Survey();
        goals.AddRange(stash.Where(item => Possible(bot, crew, item)).GroupBy(static item => item.Prefab)
            .Select(kind => kind.MinBy(item => Vector2.DistanceSquared(item.WorldPosition, bot.WorldPosition))!)
            .Select(item => CrewGoal.Pastime(Deed.Take, Prop.Held(bot, item) ? bot : Prop.Place(item), item, (1f + craving) * Lure(bot, item.Prefab)))
            .OrderByDescending(static goal => goal.Strength).Take(Choices));
    }

    public static bool Possible(AICharacter bot, FlyCrewController crew, CrewGoal goal) => goal.Thing is Item item && !bot.InWater && Level(bot) >= Itch && Possible(bot, crew, item);

    public static bool Wants(Character bot, ItemPrefab item) =>
        Vices.Any(vice => Dose.Of(item) is var dose && dose.Feeds(vice.Habit) && dose.Eases(vice.Ache) > 0f && Pain(bot, vice.Ache) >= Itch) &&
        Safe(bot, item) && bot.Inventory.FindItem(held => held.Prefab == item, recursive: true) == null;

    public static bool Safe(Character bot, ItemPrefab item)
    {
        float injury = 0f;
        foreach (var (harm, amount) in Dose.Of(item).Harms)
        {
            if (harm.AfflictionType == AfflictionPrefab.PoisonType)
            {
                return false;
            }

            float limit = Limit(harm);
            if (limit <= 0f)
            {
                injury += amount + Pending(bot, harm.Identifier);
            }
            else if (Strength(bot, harm) + Pending(bot, harm.Identifier) + amount >= limit)
            {
                return false;
            }
        }

        float eased = Vices.Where(vice => Dose.Of(item).Eases(vice.Ache) > 0f).Select(static vice => vice.Ache).Distinct()
            .Sum(ache => bot.CharacterHealth.GetAffliction(ache.Identifier)?.GetVitalityDecrease(bot.CharacterHealth) ?? 0f);

        return injury <= 0f || bot.Vitality + eased - injury >= Healthy * bot.MaxVitality;
    }

    private static bool Possible(AICharacter bot, FlyCrewController crew, Item item) =>
        !item.Removed && item.Condition > 0f && item.UseInHealthInterface && Prop.Fair(bot, item) && (Prop.Held(bot, item) || !crew.Ashore && item.Submarine == bot.Submarine &&
            item.CurrentHull is { } room && room.FireSources.Count == 0 && !CrewSenses.Flooded(room)) && Lure(bot, item.Prefab) > 0f && Safe(bot, item.Prefab);

    private static float Lure(Character bot, ItemPrefab item)
    {
        var dose = Dose.Of(item);
        return Vices.Max(vice => dose.Eases(vice.Ache) <= 0f || Pain(bot, vice.Ache) < Itch ? 0f :
            (dose.Feeds(vice.Habit) ? 1f : Cure) * MathF.Min(1f, dose.Eases(vice.Ache) / MathF.Max(Strength(bot, vice.Ache), 1f)));
    }

    private static float Pain(Character bot, AfflictionPrefab ache) =>
        Math.Clamp((Strength(bot, ache) - Relief(bot, ache)) / (2f * MathF.Max(Limit(ache), 1f)), 0f, 1f);

    private static float Strength(Character bot, AfflictionPrefab affliction) => bot.CharacterHealth.GetAffliction(affliction.Identifier)?.Strength ?? 0f;

    private static float Limit(AfflictionPrefab harm) =>
        harm.Effects.Where(static effect => effect.MaxVitalityDecrease > 0f).Select(static effect => effect.MinStrength).DefaultIfEmpty(harm.MaxStrength).Min();

    private static float Pending(Character bot, Identifier affliction) => Lasting(bot).Sum(lasting =>
        lasting.Timer * lasting.Parent.Afflictions.Where(coming => coming.Identifier == affliction).Sum(static coming => coming.Strength));

    private static float Relief(Character bot, AfflictionPrefab ache) => Lasting(bot).Sum(lasting =>
        lasting.Timer * lasting.Parent.ReduceAffliction.Where(coming => coming.AfflictionIdentifier == ache.Identifier).Sum(static coming => coming.ReduceAmount));

    private static IEnumerable<DurationListElement> Lasting(Character bot) => StatusEffect.DurationList.Where(lasting => lasting.Targets.Contains(bot));

    private static void Survey()
    {
        double age = Timing.TotalTime - surveyed;
        if (age >= 0 && age < SurveySeconds)
        {
            return;
        }

        surveyed = Timing.TotalTime;
        stash.Clear();
        stash.AddRange(Item.ItemList.Where(static item => Vices.Any(vice => Dose.Of(item.Prefab).Eases(vice.Ache) > 0f)));
    }

    private sealed class Dose
    {
        private static readonly ConditionalWeakTable<ItemPrefab, Dose> known = new();
        private readonly Dictionary<Identifier, float> gives = new();
        private readonly Dictionary<Identifier, float> eases = new();

        private Dose(ItemPrefab prefab)
        {
            var effects = prefab.ConfigElement.Element.Elements().SelectMany(static part => part.Elements()).Where(static part => Is(part, "statuseffect") && Taken(part)).ToList();
            foreach (string outcome in new[] { "onsuccess", "onfailure" })
            {
                var total = new Dictionary<(bool Eases, Identifier About), float>();
                foreach (var effect in effects.Where(effect => When(effect, outcome) || When(effect, "onuse") || When(effect, "ontreatment")))
                {
                    float seconds = MathF.Max(1f, effect.GetAttributeFloat("duration", 0f));
                    foreach (var part in effect.Elements().Where(static part => Is(part, "affliction") || Is(part, "reduceaffliction")))
                    {
                        var key = (Is(part, "reduceaffliction"), part.GetAttributeIdentifier("identifier", Identifier.Empty));
                        total[key] = total.GetValueOrDefault(key) + seconds * part.GetAttributeFloat("amount", part.GetAttributeFloat("strength", 0f));
                    }
                }

                foreach (var ((easing, about), amount) in total)
                {
                    var side = easing ? eases : gives;
                    side[about] = MathF.Max(side.GetValueOrDefault(about), amount);
                }
            }

            Harms = gives.Where(part => !eases.ContainsKey(part.Key))
                .Select(static part => (Harm: AfflictionPrefab.Prefabs.TryGet(part.Key, out var harm) ? harm : null, part.Value))
                .Where(static part => part.Harm is { IsBuff: false } harm && harm != AfflictionPrefab.OxygenLow && !Habit(harm))
                .Select(static part => (part.Harm!, part.Value)).ToList();
        }

        public List<(AfflictionPrefab Harm, float Amount)> Harms { get; }

        public bool Feeds(AfflictionPrefab habit) => gives.ContainsKey(habit.Identifier);
        public float Eases(AfflictionPrefab ache) => eases.GetValueOrDefault(ache.Identifier);

        public static Dose Of(ItemPrefab prefab) => known.GetValue(prefab, static prefab => new Dose(prefab));

        private static bool Habit(AfflictionPrefab harm) => harm.Effects.All(static effect => effect.MaxVitalityDecrease <= 0f || effect.StatusEffects.Length > 0) &&
            harm.Effects.Any(static effect => effect.StatusEffects.Length > 0);

        private static bool Taken(XElement effect) => effect.GetAttributeString("target", "").Split(',').Any(static target =>
            target.Trim().Equals("usetarget", StringComparison.OrdinalIgnoreCase) || target.Trim().Equals("character", StringComparison.OrdinalIgnoreCase));

        private static bool When(XElement effect, string moment) => effect.GetAttributeString("type", "").Equals(moment, StringComparison.OrdinalIgnoreCase);

        private static bool Is(XElement part, string name) => part.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase);
    }
}

internal sealed class Fix(Character bot, AIObjectiveManager manager, Item item) : Leisure(bot, manager)
{
    private AIObjectiveGetItem? fetch;
    private float eased;

    public override Savor Savor => eased > 0f ? new Savor(Relief: eased / CrewWork.EventSeconds) : default;

    protected override void Act(float deltaTime)
    {
        if (done)
        {
            return;
        }

        if (item.Removed || !Crave.Safe(character, item.Prefab))
        {
            Abandon = true;
            return;
        }

        if (!Prop.Held(character, item))
        {
            TryAddSubObjective(ref fetch, () => new AIObjectiveGetItem(character, item, objectiveManager, equip: false)
            {
                MustBeSpecificItem = true,
                AllowToFindDivingGear = false
            }, onAbandon: () => Abandon = true);
            return;
        }

        SteeringManager.Reset();
        float before = Crave.Level(character);
        item.ApplyTreatment(character, character, character.AnimController.MainLimb);
        eased = MathF.Max(0.01f, before - Crave.Level(character));
        Pastimes.Say(character, $"I needed that {item.Name}.", "flybraincraving");
        done = true;
    }
}
