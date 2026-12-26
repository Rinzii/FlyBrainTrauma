using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace FlyBrainTrauma;

internal sealed class Merge(Character bot, Item spare, AIObjectiveManager manager) : AIObjective(bot, manager, 1f)
{
    private static readonly Identifier Box = "ammobox".ToIdentifier();
    private static readonly Identifier Magazine = "handheldammo".ToIdentifier();
    private AIObjectiveGetItem? fetch;
    private AIObjectiveGoTo? approach;
    private Stow? stow;
    private bool merged;

    public override Identifier Identifier { get; set; } = "move item".ToIdentifier();
    protected override bool CheckObjectiveState() => spare.Removed || merged && spare.ParentInventory != character.Inventory;

    public static bool Partial(Item item) => (item.HasTag(Box) || item.HasTag(Magazine)) && item.Condition > 0f && !item.IsFullCondition &&
        item.Components.Any(static part => part.CanBeCombined);

    public static void Offer(AICharacter bot, FlyCrewController crew, List<CrewGoal> goals)
    {
        foreach (Item item in crew.Scene.Partials)
        {
            if ((item.CurrentHull == bot.CurrentHull || item.CurrentHull is { } room && crew.Scene.Routes.ContainsKey(room)) && Partner(bot, crew, item) != null)
            {
                goals.Add(new(CrewTask.Tidy, item, bot.IsSecurity ? 0.7f : 0.55f));
            }
        }
    }

    public static bool Unfinished(AICharacter bot, FlyCrewController crew, Item item) => Partner(bot, crew, item) != null ||
        item.HasTag(Box) && item.ParentInventory == bot.Inventory;

    public static Item? Partner(Character bot, FlyCrewController crew, Item spare) => Usable(bot, spare) && spare.Container?.HasTag(Tags.TurretAmmoSource) != true
        ? crew.Scene.Partials.Where(other => other != spare && other.Prefab == spare.Prefab && other.Submarine == spare.Submarine && Fuller(other, spare) && Usable(bot, other))
            .MaxBy(static other => other.Condition)
        : null;

    private static bool Fuller(Item item, Item than) => item.Condition > than.Condition || item.Condition == than.Condition && item.ID > than.ID;

    private static bool Usable(Character bot, Item item) => Partial(item) && Prop.Fair(bot, item) && item.HasAccess(bot) && item.Container?.HasTag(Tags.Weapon) != true;

    protected override void Act(float deltaTime)
    {
        if (merged)
        {
            TryAddSubObjective(ref stow, () => new Stow(character, spare, objectiveManager));
            return;
        }

        if (character.AIController is not FlyCrewController crew || Partner(character, crew, spare) is not { } partner)
        {
            merged = true;
            return;
        }

        if (spare.ParentInventory != character.Inventory)
        {
            TryAddSubObjective(ref fetch, () => new AIObjectiveGetItem(character, spare, objectiveManager, equip: true)
            {
                MustBeSpecificItem = true,
                AllowToFindDivingGear = false
            }, onAbandon: () => Abandon = true, onCompleted: () => RemoveSubObjective(ref fetch));
            return;
        }

        if (!character.CanInteractWith(partner, checkLinked: false))
        {
            TryAddSubObjective(ref approach, () => new AIObjectiveGoTo(Prop.Place(partner), character, objectiveManager, getDivingGearIfNeeded: false),
                onAbandon: () => Abandon = true,
                onCompleted: () =>
                {
                    RemoveSubObjective(ref approach);
                    Abandon = !character.CanInteractWith(partner, checkLinked: false);
                });
            return;
        }

        SteeringManager.Reset();
        merged = partner.Combine(spare, character);
        Abandon = !merged;
    }
}
