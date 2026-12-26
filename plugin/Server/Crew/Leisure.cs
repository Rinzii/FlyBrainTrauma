using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace FlyBrainTrauma;

internal abstract class Leisure(Character bot, AIObjectiveManager manager) : AIObjective(bot, manager, 1f)
{
    protected bool done { get => IsCompleted; set => IsCompleted = value; }
    public override Identifier Identifier { get; set; } = "idle".ToIdentifier();
    public abstract Savor Savor { get; }
    public virtual float Show => Savor.Vivid;
    public virtual bool Asleep => false;
    protected override bool AllowInAnySub => true;
    protected override bool CheckObjectiveState() => false;
}

internal static class Pastimes
{
    public static void Offer(AICharacter bot, FlyCrewController crew, List<CrewGoal> goals)
    {
        Toy.Offer(bot, crew, goals);
        Audience.Offer(bot, crew, goals);
        Shop.Offer(bot, crew, goals);
        Comfort.Offer(bot, crew, goals);
        Gadget.Offer(bot, crew, goals);
        Paint.Offer(bot, crew, goals);
        Talents.Offer(bot, crew, goals);
        Ambition.Offer(bot, crew, goals);
        Crave.Offer(bot, crew, goals);
    }

    public static bool Possible(AICharacter bot, FlyCrewController crew, CrewGoal goal) => goal.Deed switch
    {
        Deed.Play or Deed.Wear or Deed.Doff or Deed.Give => Toy.Possible(bot, crew, goal),
        Deed.Laze => !bot.InWater && !bot.IsClimbing,
        Deed.Watch => Audience.Possible(bot, crew, goal),
        Deed.Buy or Deed.Want => Shop.Possible(bot, crew, goal),
        Deed.Eat or Deed.Drink or Deed.Rest => Comfort.Possible(bot, crew, goal),
        Deed.Switch or Deed.Look or Deed.Pet => Gadget.Possible(bot, crew, goal),
        Deed.Paint or Deed.Clean => Paint.Possible(bot, crew, goal),
        Deed.Learn => Talents.Possible(bot, crew, goal),
        Deed.Aspire => Ambition.Possible(bot, goal),
        Deed.Take => Crave.Possible(bot, crew, goal),
        _ => false
    };

    public static Leisure? Start(Character bot, AIObjectiveManager manager, FlyCrewController crew, CrewGoal goal) => goal.Deed switch
    {
        Deed.Play or Deed.Wear or Deed.Doff or Deed.Give => new Toy(bot, manager, goal),
        Deed.Laze => new Lounge(bot, manager),
        Deed.Watch => new Audience(bot, manager, (Character)goal.Thing!),
        Deed.Buy or Deed.Want => Shop.Start(bot, manager, goal),
        Deed.Eat or Deed.Drink or Deed.Rest => Comfort.Start(bot, manager, crew, goal),
        Deed.Switch or Deed.Look or Deed.Pet => Gadget.Start(bot, manager, crew, goal),
        Deed.Paint or Deed.Clean => Paint.Start(bot, manager, crew, goal),
        Deed.Learn => Talents.Start(bot, manager, crew, goal),
        Deed.Aspire => new Resolve(bot, manager, (Aspiration)goal.Thing!),
        Deed.Take => new Fix(bot, manager, (Item)goal.Thing!),
        _ => null
    };

    public static uint Cue(CrewGoal goal) => goal.Thing is Aspiration aim ? Ambition.Cue(aim) : goal.Thing is TalentPrefab talent && Talents.Topic(talent) is { } work
        ? MemoryCue.Of(work, Talents.Cue(goal))
        : MemoryCue.Pastime(goal.Deed, goal.Deed switch
        {
            Deed.Eat or Deed.Drink or Deed.Rest => Comfort.Cue(goal),
            Deed.Switch or Deed.Look or Deed.Pet => Gadget.Cue(goal),
            Deed.Paint or Deed.Clean => Paint.Cue(goal),
            Deed.Learn => Talents.Cue(goal),
            _ => Feature(goal)
        });

    private static string Feature(CrewGoal goal) => goal.Thing switch
    {
        Item item => Quality.Of(item.Prefab),
        Ware ware => Quality.Of(ware.Item),
        Character person => person.Info?.OriginalName ?? person.SpeciesName.Value,
        _ => ""
    };

    public static string Name(CrewGoal goal) => goal.Deed switch
    {
        Deed.Eat or Deed.Drink or Deed.Rest => Comfort.Name(goal),
        Deed.Switch or Deed.Look or Deed.Pet => Gadget.Name(goal),
        Deed.Paint or Deed.Clean => Paint.Name(goal),
        Deed.Learn => Talents.Name(goal),
        Deed.Aspire => Ambition.Describe((Aspiration)goal.Thing!),
        _ => Label(goal)
    };

    public static string About(CrewGoal goal) => goal.Thing switch
    {
        Aspiration => "",
        Item when goal.Deed == Deed.Rest => "",
        Item item => item.Name,
        Ware ware => ware.Item.Name.Value,
        Character person => person.Name,
        TalentPrefab talent => talent.DisplayName.Value,
        Kit kit => kit.Liquid.Name,
        _ => goal.Deed == Deed.Laze ? "" : goal.Target switch
        {
            Item item => item.Name,
            Character person => person.Name,
            Hull room => room.DisplayName.Value,
            _ => ""
        }
    };

    public static void Say(Character fly, string line, string id)
    {
        if (GameMain.NetworkMember?.ServerSettings.DisableBotConversations != true)
        {
            fly.Speak(line, null, identifier: id.ToIdentifier());
        }
    }

    private static string Label(CrewGoal goal) => goal.Thing switch
    {
        Item item => goal.Target is Character peer && goal.Deed == Deed.Give ? $"{item.Name} to {peer.Name}" : $"{item.Name} #{item.ID}",
        Ware ware => $"{ware.Item.Name} for {ware.Price} from {ware.Merchant.Name}",
        Character person => person.Name,
        Entity entity => $"#{entity.ID}",
        _ => ""
    };
}

internal sealed class Lounge(Character bot, AIObjectiveManager manager) : Leisure(bot, manager)
{
    public override Savor Savor => new(Rest: 0.5f);
    protected override void Act(float deltaTime) => SteeringManager.Reset();
}

internal sealed class Toy(Character bot, AIObjectiveManager manager, CrewGoal goal) : Leisure(bot, manager)
{
    private const float Look = 0.6f;
    private readonly Item item = (Item)goal.Thing!;
    private readonly Deed deed = goal.Deed;
    private readonly Character? friend = goal.Target as Character;
    private AIObjectiveGetItem? fetch;
    private bool playing;

    public override Savor Savor => deed switch
    {
        Deed.Play when playing => new Savor(Vivid: 0.4f + Prop.Of(item.Prefab).Loudness),
        Deed.Give when done => new Savor(Vivid: Look, Company: 1f),
        Deed.Wear or Deed.Doff when done => new Savor(Vivid: Look),
        _ => default
    };

    public static void Offer(AICharacter bot, FlyCrewController crew, List<CrewGoal> goals)
    {
        if (bot.InWater || bot.IsClimbing)
        {
            return;
        }

        bool loaded = crew.Ashore && bot.HeldItems.Any(static held => Prop.Of(held.Prefab).Allowed && Prop.Big(held));
        foreach (Item item in bot.Inventory.AllItems)
        {
            if (Prop.Of(item.Prefab).Allowed && (!loaded || bot.HasEquippedItem(item)))
            {
                Offer(bot, crew, goals, item);
                foreach (Character peer in crew.Scene.People)
                {
                    Add(bot, crew, goals, CrewGoal.Pastime(Deed.Give, peer, item));
                }
            }
        }

        if (crew.Ashore)
        {
            return;
        }

        foreach (Item item in crew.Scene.Props)
        {
            if (!Prop.Held(bot, item) && item.CurrentHull == bot.CurrentHull)
            {
                Offer(bot, crew, goals, item);
            }
        }
    }

    private static void Offer(AICharacter bot, FlyCrewController crew, List<CrewGoal> goals, Item item)
    {
        ISpatialEntity place = Prop.Held(bot, item) ? bot : Prop.Place(item);
        Add(bot, crew, goals, CrewGoal.Pastime(Deed.Play, place, item));
        Add(bot, crew, goals, CrewGoal.Pastime(Deed.Wear, place, item));
        Add(bot, crew, goals, CrewGoal.Pastime(Deed.Doff, place, item));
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
        if (goal.Thing is not Item item || !Prop.Fair(bot, item) || bot.InWater)
        {
            return false;
        }

        var prop = Prop.Of(item.Prefab);
        bool worn = bot.HasEquippedItem(item, InvSlotType.Head);
        return goal.Deed switch
        {
            Deed.Play => prop.Playable,
            Deed.Wear => prop.Wearable && !worn && !Masked(bot),
            Deed.Doff => prop.Wearable && worn,
            Deed.Give => !worn && Prop.Held(bot, item) && goal.Target is Character peer && Friend(bot, crew, peer) && Room(peer, item),
            _ => false
        };
    }

    private static bool Masked(Character bot) => bot.Inventory.GetItemInLimbSlot(InvSlotType.Head) is { } gear && !Prop.Of(gear.Prefab).Wearable;

    private static bool Friend(AICharacter bot, FlyCrewController crew, Character peer) => peer != bot && peer.TeamID == bot.TeamID && peer.IsHuman &&
        !peer.Removed && peer.Enabled && !peer.IsDead && !peer.IsIncapacitated && !peer.IsClimbing && crew.Aboard(peer);

    private static bool Room(Character peer, Item item) => Prop.Big(item)
        ? !peer.HeldItems.Any() && peer.SelectedItem == null
        : peer.Inventory.IsAnySlotAvailable(item);

    protected override void Act(float deltaTime)
    {
        if (!Prop.Held(character, item))
        {
            playing = false;
            TryAddSubObjective(ref fetch, () => new AIObjectiveGetItem(character, item, objectiveManager, equip: deed is Deed.Play or Deed.Wear)
            {
                MustBeSpecificItem = true,
                AllowToFindDivingGear = false,
                Wear = deed == Deed.Wear
            }, onAbandon: () => Abandon = true);
            return;
        }

        SteeringManager.Reset();
        switch (deed)
        {
            case Deed.Play:
                Play();
                break;
            case Deed.Wear:
                Finish(character.HasEquippedItem(item, InvSlotType.Head) || HumanAIController.TakeItem(item, character.Inventory, equip: true, wear: true));
                break;
            case Deed.Doff:
                Finish(character.Unequip(item));
                break;
            case Deed.Give:
                Finish(friend != null && (friend.TryPutItemInAnySlot(item) || Prop.Big(item) && friend.TryPutItem(item, item.AllowedSlots)));
                break;
        }
    }

    private void Finish(bool succeeded)
    {
        done = succeeded;
        Abandon = !succeeded;
    }

    private void Play()
    {
        if (!character.HasEquippedItem(item) && !HumanAIController.TakeItem(item, character.Inventory, equip: true))
        {
            Abandon = true;
            return;
        }

        character.CursorPosition = character.Position + new Vector2(100f * character.AnimController.Dir, 0f);
        character.SetInput(InputType.Aim, false, item.RequireAimToUse);
        character.SetInput(item.IsShootable ? InputType.Shoot : InputType.Use, false, true);
        playing = true;
    }
}
