using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace FlyBrainTrauma;

internal static class Gadget
{
    private const double SurveySeconds = 30;
    private const double WatchSeconds = 1;
    private const float MonsterRange = 5000f;
    private const int MostParts = 32;
    private static readonly string[] logic =
    [
        "RelayComponent", "AndComponent", "OrComponent", "XorComponent", "NotComponent", "SignalCheckComponent", "DelayComponent", "MemoryComponent",
        "ColorComponent", "EqualsComponent", "GreaterComponent"
    ];
    private static readonly Dictionary<Item, int> switches = new();
    private static readonly Dictionary<Item, List<Turret>> scopes = new();
    private static Submarine? ship;
    private static double surveyed = double.NaN;
    private static double watched = double.NaN;
    private static bool menace;

    public static void Offer(AICharacter bot, FlyCrewController crew, List<CrewGoal> goals)
    {
        if (bot.InWater || bot.IsClimbing || crew.Ashore || bot.Submarine != Submarine.MainSub)
        {
            return;
        }

        Survey();
        foreach (Item item in switches.Keys)
        {
            if (item.CurrentHull is { } room && crew.Scene.Rooms.Contains(room))
            {
                Add(bot, crew, goals, CrewGoal.Pastime(Deed.Switch, item, item));
            }
        }

        foreach (Item item in scopes.Keys)
        {
            if (item.CurrentHull is { } room && crew.Scene.Rooms.Contains(room))
            {
                Add(bot, crew, goals, CrewGoal.Pastime(Deed.Look, item, item));
            }
        }

        foreach (Character pet in crew.Scene.People)
        {
            if (pet.AIController is EnemyAIController { PetBehavior.PlayTimer: <= 0f })
            {
                Add(bot, crew, goals, CrewGoal.Pastime(Deed.Pet, pet, pet));
            }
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
        if (bot.InWater || crew.Ashore)
        {
            return false;
        }

        return goal.Deed switch
        {
            Deed.Switch => goal.Thing is Item item && switches.ContainsKey(item) && Usable(bot, item),
            Deed.Look => goal.Thing is Item item && scopes.ContainsKey(item) && Usable(bot, item) && item.GetComponent<Controller>().User is var user &&
                (user == null || user == bot) && Quiet(crew, item),
            Deed.Pet => goal.Thing is Character pet && Tame(bot, pet),
            _ => false
        };
    }

    public static Leisure? Start(Character bot, AIObjectiveManager manager, FlyCrewController crew, CrewGoal goal) => goal.Deed switch
    {
        Deed.Switch when goal.Thing is Item item && Lamps(item) is > 0 and var lamps => new Flick(bot, manager, item, lamps),
        Deed.Look when goal.Thing is Item item && Beams(item) is { Count: > 0 } beams => new Lookout(bot, manager, item, beams[0]),
        Deed.Pet when goal.Thing is Character pet => new Petting(bot, manager, goal, pet),
        _ => null
    };

    public static string Cue(CrewGoal goal) => goal.Thing switch
    {
        Item item when goal.Deed == Deed.Switch => $"{(item.GetComponent<Controller>().IsToggle ? "flip" : "press")}{Math.Min(switches.GetValueOrDefault(item), 4)}",
        Item item when goal.Deed == Deed.Look => $"beam{scopes.GetValueOrDefault(item)?.Count ?? 0}",
        Character pet => pet.Info?.OriginalName ?? pet.SpeciesName.Value,
        _ => ""
    };

    public static string Name(CrewGoal goal) => goal.Thing switch
    {
        Item item => $"{item.Name} #{item.ID}",
        Character pet => pet.Name,
        _ => ""
    };

    public static int Lamps(Item item)
    {
        if (item.GetComponent<Controller>() is not { CanBePicked: true } || !Made(item, nameof(Controller)) || item.Connections == null)
        {
            return 0;
        }

        var seen = new HashSet<Item> { item };
        var open = new Stack<Item>();
        open.Push(item);
        int lamps = 0;
        while (open.TryPop(out Item? part))
        {
            foreach (Connection output in part.Connections!)
            {
                if (!output.IsOutput)
                {
                    continue;
                }

                if (output.CircuitBoxConnections.Count > 0)
                {
                    return 0;
                }

                foreach (Connection input in output.Recipients)
                {
                    Item next = input.Item;
                    if (input.Effects is { Count: > 0 })
                    {
                        return 0;
                    }

                    if (!seen.Add(next))
                    {
                        continue;
                    }

                    if (seen.Count > MostParts)
                    {
                        return 0;
                    }

                    if (next.GetComponent<LightComponent>() != null && Made(next))
                    {
                        ++lamps;
                    }
                    else if (next.Connections != null && next.Components.Any(static part => logic.Contains(part.GetType().Name)) && Made(next, logic))
                    {
                        open.Push(next);
                    }
                    else
                    {
                        return 0;
                    }
                }
            }
        }

        return lamps;
    }

    public static List<Turret> Beams(Item item)
    {
        var beams = new List<Turret>();
        if (item.GetComponent<Controller>() is not { CanBeSelected: true } || item.Connections?.Find(static exit => exit.Name == "position_out") is not { } aim ||
            !Calm(item) || item.linkedTo.Any(link => link is not Item light || !Beam(light)))
        {
            return beams;
        }

        foreach (Connection output in item.Connections)
        {
            if (!output.IsOutput)
            {
                continue;
            }

            if (output.CircuitBoxConnections.Count > 0)
            {
                beams.Clear();
                return beams;
            }

            foreach (Connection input in output.Recipients)
            {
                if (!Beam(input.Item))
                {
                    beams.Clear();
                    return beams;
                }

                if (output == aim && input.Item.GetComponent<Turret>() is { } beam && !beams.Contains(beam))
                {
                    beams.Add(beam);
                }
            }
        }

        return beams;
    }

    private static bool Beam(Item item) => item.GetComponent<Turret>() is { LaunchWithoutProjectile: false } && item.GetComponent<LightComponent>() != null &&
        item.GetComponent<ItemContainer>() == null && item.linkedTo.All(static link => link is Item other && other.GetComponent<ItemContainer>() == null) && Calm(item);

    private static bool Made(Item item, params string[] extra) => item.linkedTo.Count == 0 && Calm(item) &&
        item.Components.All(part => part is ConnectionPanel or Holdable or LightComponent || extra.Contains(part.GetType().Name));

    private static bool Calm(Item item) => !item.Prefab.ConfigElement.Element.Descendants()
        .Any(static part => part.Name.LocalName.Equals("statuseffect", StringComparison.OrdinalIgnoreCase));

    private static bool Usable(Character bot, Item item) => !item.Removed && item.Condition > 0f && item.Submarine == Submarine.MainSub &&
        item.IsInteractable(bot) && !item.IgnoreByAI(bot);

    private static bool Tame(Character bot, Character pet) => pet is { IsPet: true, IsDead: false, Removed: false, Enabled: true, IsIncapacitated: false, SelectedBy: null } &&
        pet.AIController is EnemyAIController { IsInAggressiveState: false, PetBehavior: { } behavior } && behavior.CanPlayWith(bot) && pet.Submarine == bot.Submarine;

    private static bool Quiet(FlyCrewController crew, Item scope)
    {
        var scene = crew.Scene;
        if (Menace() || scene.Burning.Count > 0 || scene.Threatened || scene.Intrusions.Count > 0 || scene.Orders.Count > 0 ||
            scene.Guns.Any(post => scene.Besieged(post.Gun)))
        {
            return false;
        }

        var beams = scopes.GetValueOrDefault(scope);
        return GameMain.GameSession?.CrewManager is not { } manager || !manager.ActiveOrders.Any(call =>
            call.Order?.TargetEntity is Item target && (target == scope || beams != null && beams.Any(beam => beam.Item == target)));
    }

    private static bool Menace()
    {
        double now = Timing.TotalTime;
        if (Math.Abs(now - watched) < WatchSeconds)
        {
            return menace;
        }

        watched = now;
        menace = Submarine.MainSub is not { } home || Shore.Trouble(home) != null || Character.CharacterList.Any(other =>
            other is { IsDead: false, Removed: false, Enabled: true, IsInAggressiveState: true } && other.Submarine != home &&
            Vector2.DistanceSquared(other.WorldPosition, home.WorldPosition) < MonsterRange * MonsterRange);
        return menace;
    }

    private static void Survey()
    {
        double now = Timing.TotalTime;
        if (ship == Submarine.MainSub && Math.Abs(now - surveyed) < SurveySeconds)
        {
            return;
        }

        surveyed = now;
        ship = Submarine.MainSub;
        switches.Clear();
        scopes.Clear();
        if (ship == null)
        {
            return;
        }

        foreach (Item item in Item.ItemList)
        {
            if (item.Removed || item.Submarine != ship || item.GetComponent<Controller>() is not { } controls)
            {
                continue;
            }

            if (controls.CanBePicked && Lamps(item) is > 0 and var lamps)
            {
                switches[item] = lamps;
            }
            else if (controls.CanBeSelected && Beams(item) is { Count: > 0 } beams)
            {
                scopes[item] = beams;
            }
        }
    }
}

internal sealed class Flick(Character bot, AIObjectiveManager manager, Item item, int lamps) : Leisure(bot, manager)
{
    public override Savor Savor => done ? new Savor(Vivid: MathF.Min(1.5f, 0.4f + 0.1f * lamps)) : default;

    protected override void Act(float deltaTime)
    {
        SteeringManager.Reset();
        done = item.TryInteract(character, forceSelectKey: true);
        Abandon = !done;
    }
}

internal sealed class Lookout(Character bot, AIObjectiveManager manager, Item scope, Turret beam) : Leisure(bot, manager)
{
    private const float Gaze = 0.7f;
    private const float SweepSeconds = 16f;
    private const float Reach = 1500f;
    private readonly Controller controls = scope.GetComponent<Controller>()!;
    private bool tried;

    public override Savor Savor => Looking ? new Savor(Vivid: Gaze) : default;

    private bool Looking => character.SelectedItem == scope && controls.User == character;

    protected override void Act(float deltaTime)
    {
        SteeringManager.Reset();
        if (!Looking)
        {
            if (tried || !scope.TryInteract(character, forceSelectKey: true))
            {
                Abandon = true;
            }

            tried = true;
            return;
        }

        Vector2 limits = beam.RotationLimits;
        float middle = MathHelper.ToRadians((limits.X + limits.Y) / 2f);
        float swing = MathHelper.ToRadians((limits.Y - limits.X) * 0.4f);
        float angle = middle + swing * MathF.Sin((float)(Timing.TotalTime * MathHelper.TwoPi / SweepSeconds));
        Vector2 target = beam.Item.WorldPosition + Reach * new Vector2(MathF.Cos(angle), -MathF.Sin(angle));
        character.CursorPosition = target - (character.Submarine?.Position ?? Vector2.Zero);
    }

    public override void OnDeselected()
    {
        base.OnDeselected();
        if (character.SelectedItem == scope)
        {
            character.SelectedItem = null;
        }
    }
}

internal sealed class Petting(Character bot, AIObjectiveManager manager, CrewGoal goal, Character pet) : Leisure(bot, manager)
{
    private const float Fuss = 0.6f;
    private const float Fond = 0.5f;
    private AIObjectiveGoTo? approach;

    public override Savor Savor => done ? new Savor(Vivid: Fuss, Company: Fond) : default;

    protected override void Act(float deltaTime)
    {
        if (pet.AIController is not EnemyAIController { PetBehavior: { } behavior })
        {
            Abandon = true;
            return;
        }

        if (!CrewAction.InReach(character, goal))
        {
            TryAddSubObjective(ref approach, () => CrewAction.Navigate(character, objectiveManager, goal), onAbandon: () => Abandon = true);
            return;
        }

        SteeringManager.Reset();
        if (behavior.PlayTimer > 0f)
        {
            return;
        }

        behavior.Play(character);
        done = behavior.PlayTimer > 0f;
        Abandon = !done;
    }
}
