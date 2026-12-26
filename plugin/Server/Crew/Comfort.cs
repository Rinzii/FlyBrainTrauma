using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace FlyBrainTrauma;

internal static class Comfort
{
    public const float MealSeconds = 15f;
    private const double SurveySeconds = 10;
    private const float StationGap = 50f;
    private const float UnderWay = 0.25f;
    private static readonly Identifier drunk = "drunk".ToIdentifier();
    private static readonly List<Item> pantry = new();
    private static readonly List<Item> seats = new();
    private static double surveyed = double.NaN;
    private static int captains;

    public static void Offer(AICharacter bot, FlyCrewController crew, List<CrewGoal> goals)
    {
        if (bot.InWater || bot.IsClimbing)
        {
            return;
        }

        Survey();
        foreach (Item item in bot.Inventory.AllItems)
        {
            Offer(bot, crew, goals, bot, item);
        }

        if (!crew.Ashore)
        {
            foreach (Item item in pantry)
            {
                if (!Prop.Held(bot, item) && Prop.Place(item) is { } place && place.CurrentHull == bot.CurrentHull)
                {
                    Offer(bot, crew, goals, place, item);
                }
            }
        }

        foreach (Item seat in seats)
        {
            if (seat.CurrentHull is { } room && crew.Scene.Rooms.Contains(room))
            {
                Add(bot, crew, goals, CrewGoal.Pastime(Deed.Rest, seat, seat));
            }
        }
    }

    private static void Offer(AICharacter bot, FlyCrewController crew, List<CrewGoal> goals, ISpatialEntity place, Item item)
    {
        var fare = Fare.Of(item.Prefab);
        if (fare.Food)
        {
            Add(bot, crew, goals, CrewGoal.Pastime(Deed.Eat, place, item));
        }

        if (fare.Dose > 0f)
        {
            Add(bot, crew, goals, CrewGoal.Pastime(Deed.Drink, place, item));
        }
    }

    private static void Add(AICharacter bot, FlyCrewController crew, List<CrewGoal> goals, CrewGoal goal)
    {
        if (Possible(bot, crew, goal) && CrewScene.Visible(bot, goal.Target))
        {
            goals.Add(goal);
        }
    }

    public static bool Possible(AICharacter bot, FlyCrewController crew, CrewGoal goal)
    {
        if (goal.Thing is not Item item || bot.InWater || !Prop.Fair(bot, item))
        {
            return false;
        }

        return goal.Deed switch
        {
            Deed.Eat => Fare.Of(item.Prefab).Food,
            Deed.Drink => Fare.Of(item.Prefab).Dose is > 0f and var dose && Sober(bot, dose) && Calm(bot, crew),
            Deed.Rest => Lying(item) != null && item.GetComponent<Controller>().User is var user && (user == null || user == bot),
            _ => false
        };
    }

    public static Leisure? Start(Character bot, AIObjectiveManager manager, FlyCrewController crew, CrewGoal goal) => goal.Deed switch
    {
        Deed.Eat or Deed.Drink when goal.Thing is Item => new Meal(bot, manager, goal),
        Deed.Rest when goal.Thing is Item seat && Lying(seat) is { } lying => new Repose(bot, manager, seat, lying),
        _ => null
    };

    public static string Cue(CrewGoal goal) => goal.Thing is not Item item ? "" : goal.Deed switch
    {
        Deed.Eat => $"chew{(int)Fare.Of(item.Prefab).Chew}",
        Deed.Drink => $"dose{(int)(Fare.Of(item.Prefab).Dose / 10f)}",
        Deed.Rest => Lying(item) == true ? "lie" : "sit",
        _ => ""
    };

    public static string Name(CrewGoal goal) => goal.Thing is Item item ? $"{item.Name} #{item.ID}" : "";

    public static bool Snack(ItemPrefab item) => Fare.Of(item) is var fare && (fare.Food || fare.Dose > 0f && fare.Dose < Tipsy());

    public static float Tipsy()
    {
        if (!AfflictionPrefab.Prefabs.TryGet(drunk, out var prefab))
        {
            return 0f;
        }

        float tipsy = prefab.MaxStrength;
        foreach (var effect in prefab.Effects)
        {
            if (effect.StatusEffects.Length > 0)
            {
                tipsy = MathF.Min(tipsy, effect.MinStrength);
            }
        }

        return tipsy;
    }

    public static float Drunk(Character bot)
    {
        float pending = 0f;
        foreach (var lasting in StatusEffect.DurationList)
        {
            if (!lasting.Targets.Contains(bot))
            {
                continue;
            }

            foreach (var affliction in lasting.Parent.Afflictions)
            {
                if (affliction.Identifier == drunk)
                {
                    pending += affliction.Strength * lasting.Timer;
                }
            }
        }

        return (bot.CharacterHealth.GetAffliction(drunk)?.Strength ?? 0f) + pending;
    }

    private static bool Sober(Character bot, float dose) => Drunk(bot) + dose < Tipsy();

    private static bool Calm(AICharacter bot, FlyCrewController crew)
    {
        var scene = crew.Scene;
        if (scene.Trouble != null || scene.Burning.Count > 0 || scene.Threatened || scene.Casualties.Count > 0 || scene.Intrusions.Count > 0 ||
            scene.Orders.Count > 0)
        {
            return false;
        }

        return !bot.IsCaptain || captains > 1 || Submarine.MainSub is not { } ship || ship.DockedTo.Any() || ship.Velocity.LengthSquared() <= UnderWay;
    }

    public static bool? Lying(Item seat)
    {
        if (seat.Components.Count != 1 || seat.GetComponent<Controller>() is not { IsSecondaryItem: true, CanBeSelected: true, CanBeSelectedByCharacters: true } controller ||
            seat.Connections != null || seat.linkedTo.Count > 0)
        {
            return null;
        }

        Vector2? head = null;
        Vector2? waist = null;
        foreach (var limb in controller.LimbPositions)
        {
            if (limb.LimbType == LimbType.Head)
            {
                head = limb.Position;
            }
            else if (limb.LimbType == LimbType.Waist)
            {
                waist = limb.Position;
            }
        }

        if (head is not { } top || waist is not { } hips)
        {
            return null;
        }

        return MathF.Abs(top.Y - hips.Y) < MathF.Abs(top.X - hips.X);
    }

    private static void Survey()
    {
        double now = Timing.TotalTime;
        if (Math.Abs(now - surveyed) < SurveySeconds)
        {
            return;
        }

        surveyed = now;
        pantry.Clear();
        seats.Clear();
        foreach (Item item in Item.ItemList)
        {
            if (item.Removed || item.Submarine is not { Info: { IsPlayer: true } or { IsOutpost: true } } place)
            {
                continue;
            }

            var fare = Fare.Of(item.Prefab);
            if ((fare.Food || fare.Dose > 0f) && place == Submarine.MainSub)
            {
                pantry.Add(item);
            }
            else if (item.ParentInventory == null && item.CurrentHull != null && Lying(item) != null && !Stationed(item))
            {
                seats.Add(item);
            }
        }

        captains = Character.CharacterList.Count(static person => person is { IsCaptain: true, IsDead: false, Removed: false, IsHuman: true } &&
            person.IsOnPlayerTeam && person.Submarine == Submarine.MainSub);
    }

    private static bool Stationed(Item seat) => Item.RepairableItems.Any(device => device != seat && device.CurrentHull == seat.CurrentHull &&
        MathF.Abs(device.WorldPosition.X - seat.WorldPosition.X) < (device.Rect.Width + seat.Rect.Width) / 2f + StationGap &&
        device.Components.Any(static part => part.CanBeSelected && part is not ItemContainer));

    private sealed class Fare
    {
        private static readonly ConditionalWeakTable<ItemPrefab, Fare> known = new();

        private Fare(ItemPrefab prefab)
        {
            var config = prefab.ConfigElement.Element;
            Chew = config.Elements().Where(static part => Is(part, "holdable")).SelectMany(static part => part.Elements())
                .Where(static effect => Is(effect, "statuseffect") && Is(effect.GetAttributeString("type", ""), "onsecondaryuse") && Self(effect))
                .Select(static effect => -effect.GetAttributeFloat("condition", 0f)).DefaultIfEmpty(0f).Max();
            if (Chew <= 0f)
            {
                return;
            }

            Chew = 100f / Chew;
            var afflictions = config.Descendants().Where(static part => Is(part, "affliction")).ToList();
            bool medical = prefab.Tags.Contains("medical");
            bool harmless = afflictions.All(static part => Buff(part));
            bool treatment = config.Descendants().Any(static part => Is(part, "suitabletreatment") && part.GetAttributeFloat("suitability", 0f) > 0f);
            bool tagged = prefab.Tags.Any(static tag => tag.Value.EndsWith("fooditem", StringComparison.OrdinalIgnoreCase) || tag == "snackitem") ||
                Is(prefab.Subcategory ?? "", "food");
            Food = harmless && !treatment && (tagged || !medical && afflictions.Count > 0);

            float dose = afflictions.Where(static part => part.GetAttributeIdentifier("identifier", Identifier.Empty) == drunk)
                .Sum(static part => part.GetAttributeFloat("amount", part.GetAttributeFloat("strength", 0f)) * MathF.Max(1f, part.Parent!.GetAttributeFloat("duration", 0f)));
            bool clean = afflictions.All(static part => part.GetAttributeIdentifier("identifier", Identifier.Empty) == drunk || Buff(part));
            Dose = !medical && clean ? dose : 0f;
        }

        public float Chew { get; }
        public bool Food { get; }
        public float Dose { get; }

        public static Fare Of(ItemPrefab prefab) => known.GetValue(prefab, static prefab => new Fare(prefab));

        private static bool Is(XElement part, string name) => Is(part.Name.LocalName, name);

        private static bool Is(string text, string name) => text.Equals(name, StringComparison.OrdinalIgnoreCase);

        private static bool Self(XElement effect) => effect.GetAttributeString("target", "").Split(',').Any(static target => Is(target.Trim(), "this"));

        private static bool Buff(XElement part) =>
            AfflictionPrefab.Prefabs.TryGet(part.GetAttributeIdentifier("identifier", Identifier.Empty), out var prefab) && prefab.IsBuff;
    }
}

internal sealed class Meal(Character bot, AIObjectiveManager manager, CrewGoal goal) : Leisure(bot, manager)
{
    private const float Taste = 0.3f;
    private const float Buzz = 0.6f;
    private readonly Item item = (Item)goal.Thing!;
    private readonly Deed deed = goal.Deed;
    private AIObjectiveGetItem? fetch;
    private float left = float.NaN;
    private bool chewing;

    public override Savor Savor => !chewing ? default : deed == Deed.Eat ? new Savor(Vivid: Taste, Food: 1f / Comfort.MealSeconds) : new Savor(Vivid: Buzz);

    protected override void Act(float deltaTime)
    {
        chewing = false;
        if (item.Removed || item.Condition <= 0f)
        {
            done = true;
            return;
        }

        if (!Prop.Held(character, item))
        {
            TryAddSubObjective(ref fetch, () => new AIObjectiveGetItem(character, item, objectiveManager, equip: true)
            {
                MustBeSpecificItem = true,
                AllowToFindDivingGear = false
            }, onAbandon: () => Abandon = true);
            return;
        }

        if (!character.HasEquippedItem(item) && !HumanAIController.TakeItem(item, character.Inventory, equip: true))
        {
            Abandon = true;
            return;
        }

        SteeringManager.Reset();
        character.CursorPosition = character.Position + new Vector2(100f * character.AnimController.Dir, 0f);
        character.SetInput(InputType.Aim, false, true);
        chewing = item.Condition < left;
        left = item.Condition;
    }

    public override void OnDeselected()
    {
        base.OnDeselected();
        if (!item.Removed && character.HasEquippedItem(item))
        {
            character.Unequip(item);
        }
    }
}

internal sealed class Repose(Character bot, AIObjectiveManager manager, Item seat, bool lying) : Leisure(bot, manager)
{
    private const float Sitting = 0.4f;
    private bool tried;

    public override Savor Savor => Seated ? new Savor(Rest: lying ? 1f : Sitting) : default;
    public override bool Asleep => lying && Seated;

    private bool Seated => character.SelectedSecondaryItem == seat && seat.GetComponent<Controller>()?.User == character;

    protected override void Act(float deltaTime)
    {
        SteeringManager.Reset();
        if (Seated)
        {
            return;
        }

        if (tried || !seat.TryInteract(character, forceSelectKey: true))
        {
            Abandon = true;
        }

        tried = true;
    }

    public override void OnDeselected()
    {
        base.OnDeselected();
        if (character.SelectedSecondaryItem == seat)
        {
            character.ReleaseSecondaryItem();
        }
    }
}
