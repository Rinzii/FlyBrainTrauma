using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace FlyBrainTrauma;

internal static class Arms
{
    private const float Worthy = 25f;
    private const float WoundedBeast = 0.3f;
    private const float HandyMeters = 25f;
    private const int Choices = 3;
    private static readonly Identifier Weapon = "weapon".ToIdentifier();

    public static bool Is(Item item) => item.HasTag(Weapon) && item.Components.Exists(static part => part.CombatPriority >= Worthy);

    public static bool Ready(Character person) => Punch(person) >= Worthy;

    public static float Might(Character person)
    {
        float health = person.MaxVitality > 0f ? person.Vitality / person.MaxVitality : 0f;
        return person.IsHuman ? Odds.Might(health, Punch(person), person.IsSecurity)
            : Math.Clamp(health, WoundedBeast, 1f) * (person.Params.AI?.CombatStrength ?? 0f);
    }

    public static bool Wanted(AICharacter bot, FlyCrewController controller, Item weapon) =>
        controller.Scene.Menaced && Loose(bot, controller, weapon);

    public static void Offer(AICharacter bot, FlyCrewController controller, List<CrewGoal> goals)
    {
        if (!controller.Scene.Menaced)
        {
            return;
        }

        var racked = controller.Scene.Weapons.Where(weapon => Loose(bot, controller, weapon))
            .OrderByDescending(weapon => Punch(weapon, bot) / (1f + Distance(bot, weapon) / HandyMeters)).Take(Choices);
        foreach (Item weapon in racked)
        {
            goals.Add(new(CrewTask.Fetch, weapon, bot.IsSecurity ? 0.95f : 0.85f));
        }
    }

    private static float Punch(Character person)
    {
        float best = 0f;
        person.Inventory?.FindItem(item =>
        {
            best = MathF.Max(best, Punch(item, person));
            return false;
        }, recursive: true);

        return best;
    }

    private static float Punch(Item item, Character user)
    {
        float best = 0f;
        foreach (ItemComponent part in item.Components)
        {
            if (part.CombatPriority > best && !part.IsEmpty(user))
            {
                best = part.CombatPriority;
            }
        }

        return best;
    }

    private static float Distance(Character bot, Item weapon) => ConvertUnits.ToSimUnits(Vector2.Distance(bot.WorldPosition, weapon.WorldPosition));

    private static bool Loose(AICharacter bot, FlyCrewController controller, Item weapon) => !weapon.Removed && weapon.Condition > 0f &&
        weapon.GetRootInventoryOwner() is not Character && Punch(weapon, bot) >= Punch(bot) + Worthy && weapon.HasAccess(bot) &&
        (weapon.Container?.GetComponent<ItemContainer>()?.HasRequiredItems(bot, addMessage: false) ?? true) &&
        AIObjectiveGoTo.GetTargetHull(weapon.GetRootInventoryOwner() ?? weapon) is { } room &&
        (room == bot.CurrentHull || controller.Scene.Routes.ContainsKey(room)) && !controller.Scene.Avoids(room) &&
        !controller.Scene.Muster.Holds(room, bot, controller.Scene);
}
