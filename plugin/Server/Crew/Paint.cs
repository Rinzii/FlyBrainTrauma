using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace FlyBrainTrauma;

internal sealed record Kit(Item Sprayer, Item Liquid);

internal static class Paint
{
    private const double SurveySeconds = 2;
    private const float Trace = 0.01f;
    private static readonly Type? nozzle = typeof(ItemComponent).Assembly.GetType("Barotrauma.Items.Components.Sprayer");
    private static readonly FieldInfo? palette = nozzle?.GetField("LiquidColors");
    private static readonly ConditionalWeakTable<Character, StrongBox<float>> turns = new();
    private static readonly ConditionalWeakTable<ItemPrefab, StrongBox<bool>> supplies = new();
    private static readonly List<Item> sprayers = new();
    private static readonly List<Item> cans = new();
    private static readonly HashSet<Hull> marked = new();
    private static double surveyed = double.NegativeInfinity;

    public static void Steer(Character bot, float turn) => turns.GetOrCreateValue(bot).Value = turn;

    public static float Turn(Character bot) => turns.TryGetValue(bot, out var turn) ? turn.Value : 0f;

    public static void Offer(AICharacter bot, FlyCrewController crew, List<CrewGoal> goals)
    {
        if (Wall(bot, crew) is not { } room)
        {
            return;
        }

        Survey();
        foreach (Item sprayer in sprayers)
        {
            if (!Near(bot, sprayer, room))
            {
                continue;
            }

            if (Loaded(sprayer) is { } loaded)
            {
                Add(bot, crew, goals, Deed.Paint, new Kit(sprayer, loaded));
                Add(bot, crew, goals, Deed.Clean, new Kit(sprayer, loaded));
                continue;
            }

            foreach (Item can in cans)
            {
                if (Near(bot, can, room))
                {
                    Add(bot, crew, goals, Deed.Paint, new Kit(sprayer, can));
                }
            }
        }
    }

    private static void Add(AICharacter bot, FlyCrewController crew, List<CrewGoal> goals, Deed deed, Kit kit)
    {
        var goal = CrewGoal.Pastime(deed, Prop.Held(bot, kit.Sprayer) ? bot : Prop.Place(kit.Sprayer), kit);
        if (Possible(bot, crew, goal) && CrewScene.Visible(bot, goal.Target))
        {
            goals.Add(goal);
        }
    }

    public static bool Possible(AICharacter bot, FlyCrewController crew, CrewGoal goal)
    {
        if (goal.Thing is not Kit kit || Shade(kit) is not { } color || Wall(bot, crew) is not { } room || kit.Liquid.Condition <= 0f ||
            !Near(bot, kit.Sprayer, room))
        {
            return false;
        }

        Survey();
        Item? loaded = Loaded(kit.Sprayer);
        return goal.Deed switch
        {
            Deed.Paint => color.A > 0 && (loaded == kit.Liquid || loaded == null && Near(bot, kit.Liquid, room)),
            Deed.Clean => color.A == 0 && loaded == kit.Liquid && marked.Contains(room),
            _ => false
        };
    }

    public static Leisure? Start(Character bot, AIObjectiveManager manager, FlyCrewController crew, CrewGoal goal) =>
        goal.Thing is Kit kit && Nozzle(kit.Sprayer) is { } part && kit.Sprayer.GetComponent<ItemContainer>() is { } tank && Shade(kit) is { } color
            ? new Spray(bot, manager, goal.Deed, kit, part, tank, color) : null;

    public static string Cue(CrewGoal goal) =>
        goal.Thing is Kit kit && Shade(kit) is { } color ? $"{color.R / 32}.{color.G / 32}.{color.B / 32}.{color.A / 32}" : "";

    public static string Name(CrewGoal goal) => goal.Thing is Kit kit ? $"{kit.Liquid.Name} #{kit.Liquid.ID} in {kit.Sprayer.Name} #{kit.Sprayer.ID}" : "";

    public static bool Supply(ItemPrefab item) => supplies.GetValue(item, static prefab => new StrongBox<bool>(Part(prefab) != null ||
        ItemPrefab.Prefabs.Any(sprayer => Part(sprayer) is { } part && Paints(part, prefab.Identifier)))).Value;

    private static XElement? Part(ItemPrefab prefab) => nozzle == null ? null : prefab.ConfigElement?.Element.Elements()
        .FirstOrDefault(part => part.Name.LocalName.Equals(nozzle.Name, StringComparison.OrdinalIgnoreCase));

    private static bool Paints(XElement part, Identifier liquid) => part.Elements()
        .Where(static colors => colors.Name.LocalName.Equals("paintcolors", StringComparison.OrdinalIgnoreCase)).SelectMany(static colors => colors.Elements())
        .Any(paint => paint.GetAttributeIdentifier("paintitem", Identifier.Empty) == liquid && paint.GetAttributeColor("color", Color.Transparent).A > 0);

    public static Item? Loaded(Item sprayer) => sprayer.GetComponent<ItemContainer>()?.Inventory.FirstOrDefault();

    public static bool Marked(BackgroundSection section) => section.ColorStrength > Trace && section.Color != section.DirtColor;

    public static float Setting(ItemComponent part, string name) =>
        part.SerializableProperties.TryGetValue(name.ToIdentifier(), out var property) && property.GetValue(part) is float value ? value : 0f;

    private static ItemComponent? Nozzle(Item item) => nozzle == null ? null : item.Components.FirstOrDefault(nozzle.IsInstanceOfType);

    private static Color? Shade(Kit kit) => Nozzle(kit.Sprayer) is { } part ? Shade(part, kit.Liquid) : null;

    private static Color? Shade(ItemComponent part, Item liquid) =>
        palette?.GetValue(part) is ImmutableDictionary<Identifier, Color> colors && colors.TryGetValue(liquid.Prefab.Identifier, out Color color) ? color : null;

    private static Hull? Wall(AICharacter bot, FlyCrewController crew) =>
        !crew.Ashore && !bot.InWater && !bot.IsClimbing && bot.CurrentHull is { SupportsPaintedColors: true, IsWetRoom: false } room &&
        room.Submarine != null && room.Submarine == Submarine.MainSub ? room : null;

    private static bool Near(AICharacter bot, Item item, Hull room) =>
        Prop.Fair(bot, item) && (Prop.Held(bot, item) || Prop.Place(item).CurrentHull == room);

    private static void Survey()
    {
        if (Timing.TotalTime >= surveyed && Timing.TotalTime < surveyed + SurveySeconds)
        {
            return;
        }

        surveyed = Timing.TotalTime;
        sprayers.Clear();
        cans.Clear();
        marked.Clear();
        if (Submarine.MainSub is not { } ship)
        {
            return;
        }

        foreach (Item item in Item.ItemList)
        {
            if (item.Submarine == ship && Nozzle(item) != null && item.GetComponent<ItemContainer>() != null)
            {
                sprayers.Add(item);
            }
        }

        if (sprayers.Count == 0)
        {
            return;
        }

        foreach (Item item in Item.ItemList)
        {
            if (item.Submarine == ship && item.Condition > 0f && (item.Container == null || Nozzle(item.Container) == null) &&
                sprayers.Exists(sprayer => Shade(Nozzle(sprayer)!, item) is { A: > 0 } && sprayer.GetComponent<ItemContainer>().CanBeContained(item)))
            {
                cans.Add(item);
            }
        }

        foreach (Hull room in Hull.HullList)
        {
            if (room.Submarine == ship && room.BackgroundSections is { } sections && sections.Exists(Marked))
            {
                marked.Add(room);
            }
        }
    }
}

internal sealed class Spray(Character bot, AIObjectiveManager manager, Deed deed, Kit kit, ItemComponent part, ItemContainer tank, Color color)
    : Leisure(bot, manager)
{
    private const float TurnRate = 2f;
    private const float Stroke = 120f;
    private const float Reach = 0.8f;
    private const float Edge = 8f;
    private const float Full = 0.7f;
    private const int Alike = 30;
    private readonly List<BackgroundSection> patch = new(9);
    private readonly float range = Paint.Setting(part, "range");
    private readonly float strength = Paint.Setting(part, deed == Deed.Paint ? "spraystrength" : "cleanstrength");
    private AIObjectiveGetItem? fetch;
    private Vector2? pen;
    private float heading;
    private float vivid;

    public override Savor Savor => vivid > 0f ? new Savor(Vivid: vivid) : default;

    protected override void Act(float deltaTime)
    {
        vivid = 0f;
        bool loaded = Paint.Loaded(kit.Sprayer) == kit.Liquid;
        Item? need = !Prop.Held(character, kit.Sprayer) ? kit.Sprayer : !loaded && !Prop.Held(character, kit.Liquid) ? kit.Liquid : null;
        if (need != null)
        {
            pen = null;
            TryAddSubObjective(ref fetch, () => new AIObjectiveGetItem(character, need, objectiveManager, equip: need == kit.Sprayer)
            {
                MustBeSpecificItem = true,
                AllowToFindDivingGear = false
            }, onAbandon: () => Abandon = true);
            return;
        }

        if (!character.HasEquippedItem(kit.Sprayer) && !HumanAIController.TakeItem(kit.Sprayer, character.Inventory, equip: true) ||
            !loaded && !tank.Inventory.TryPutItem(kit.Liquid, character) || character.CurrentHull is not { } room)
        {
            Abandon = true;
            return;
        }

        SteeringManager.Reset();
        Vector2 point = Aim(room, deltaTime);
        character.CursorPosition = point - (character.Submarine?.Position ?? Vector2.Zero);
        character.SetInput(InputType.Aim, false, true);
        vivid = Brush(room, point, deltaTime);
        if (vivid > 0f)
        {
            character.SetInput(InputType.Shoot, false, true);
        }
    }

    public override void OnDeselected()
    {
        base.OnDeselected();
        if (character.HasEquippedItem(kit.Sprayer))
        {
            character.Unequip(kit.Sprayer);
        }
    }

    private Vector2 Aim(Hull room, float deltaTime)
    {
        Vector2 hand = character.WorldPosition;
        float reach = range * Reach;
        if (pen is not { } point)
        {
            heading = character.AnimController.Dir > 0f ? 0f : MathF.PI;
            point = hand + new Vector2(character.AnimController.Dir * reach * 0.5f, 50f);
        }
        else if (deed == Deed.Paint)
        {
            float turn = Paint.Turn(character);
            heading += turn * TurnRate * deltaTime;
            point += new Vector2(MathF.Cos(heading), MathF.Sin(heading)) * MathF.Abs(turn) * Stroke * deltaTime;
        }
        else if (Smudge(room, point, hand, reach) is { } mark)
        {
            Vector2 way = mark - point;
            float step = Stroke * deltaTime;
            point = way.Length() <= step ? mark : point + Vector2.Normalize(way) * step;
        }

        Rectangle wall = room.WorldRect;
        point.X = Math.Clamp(point.X, wall.X + Edge, wall.Right - Edge);
        point.Y = Math.Clamp(point.Y, wall.Y - wall.Height + Edge, wall.Y - Edge);
        Vector2 offset = point - hand;
        if (offset.Length() > reach)
        {
            point = hand + offset * (reach / offset.Length());
        }

        pen = point;
        return point;
    }

    private static Vector2? Smudge(Hull room, Vector2 point, Vector2 hand, float reach)
    {
        Vector2? nearest = null;
        float closest = float.MaxValue;
        Vector2 middle = new(Hull.BackgroundSectionSize / 2f, -Hull.BackgroundSectionSize / 2f);
        foreach (BackgroundSection section in room.BackgroundSections)
        {
            Vector2 spot = room.GetBackgroundSectionWorldPos(section) + middle;
            float distance = Vector2.DistanceSquared(spot, point);
            if (Paint.Marked(section) && distance < closest && Vector2.DistanceSquared(spot, hand) <= reach * reach)
            {
                nearest = spot;
                closest = distance;
            }
        }

        return nearest;
    }

    private float Brush(Hull room, Vector2 point, float deltaTime)
    {
        patch.Clear();
        for (int x = -1; x <= 1; x++)
        {
            for (int y = -1; y <= 1; y++)
            {
                if (room.GetBackgroundSection(point + new Vector2(x, y) * Hull.BackgroundSectionSize) is { } section && !patch.Contains(section))
                {
                    patch.Add(section);
                }
            }
        }

        if (patch.Count == 0 || kit.Liquid.Removed || kit.Liquid.Condition <= 0f)
        {
            return 0f;
        }

        float fresh = patch.Sum(Fresh);
        if (fresh <= 0f)
        {
            return 0f;
        }

        float dose = strength / patch.Count * deltaTime;
        foreach (BackgroundSection section in patch)
        {
            if (deed == Deed.Paint)
            {
                room.IncreaseSectionColorOrStrength(section, color, dose, requiresUpdate: true, isCleaning: false);
            }
            else
            {
                room.CleanSection(section, -dose, updateRequired: true);
            }
        }

        return (deed == Deed.Paint ? 1.5f * color.A / 255f : 1f) * fresh / patch.Count;
    }

    private float Fresh(BackgroundSection section)
    {
        float cover = Math.Min(1f, section.ColorStrength / Full);
        if (deed != Deed.Paint)
        {
            return Paint.Marked(section) ? cover : 0f;
        }

        bool same = Math.Abs(section.Color.R - color.R) + Math.Abs(section.Color.G - color.G) + Math.Abs(section.Color.B - color.B) < Alike;
        return same ? 1f - cover : 1f;
    }
}
