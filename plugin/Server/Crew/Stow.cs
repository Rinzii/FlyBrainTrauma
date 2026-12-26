using Barotrauma;
using Barotrauma.Items.Components;

namespace FlyBrainTrauma;

internal sealed class Stow(Character bot, Item load, AIObjectiveManager manager) : AIObjective(bot, manager, 1f)
{
    private AIObjectiveMoveItem? move;

    public override Identifier Identifier { get; set; } = "move item".ToIdentifier();
    protected override bool CheckObjectiveState() => load.ParentInventory != character.Inventory;

    protected override void Act(float deltaTime)
    {
        if (!HumanAIController.FindSuitableContainer(load, out Item locker))
        {
            return;
        }

        if (locker?.GetComponent<ItemContainer>() is not { } store)
        {
            load.Drop(character);
            return;
        }

        TryAddSubObjective(ref move, () => new AIObjectiveMoveItem(character, load, objectiveManager, targetContainer: store),
            onAbandon: () =>
            {
                if (load.ParentInventory == character.Inventory)
                {
                    load.Drop(character);
                }
            });
    }
}
