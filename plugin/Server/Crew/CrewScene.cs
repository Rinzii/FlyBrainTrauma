using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using Microsoft.Xna.Framework;

namespace FlyBrainTrauma;

internal sealed class CrewIndex
{
    public readonly SpatialBins<Character> Characters = new();
    public readonly SpatialBins<Item> Equipment = new();
    public readonly List<Reactor> Reactors = new();
    public readonly HashSet<Reactor> ShutdownOrders = new();
    public readonly Dictionary<Item, Character> ReactorOperators = new();

    public void Update(HashSet<Character> observed, Character.OnDeathHandler onDeath)
    {
        ShutdownOrders.Clear();
        Characters.Clear();
        foreach (Character person in Character.CharacterList)
        {
            if (person.Removed)
            {
                continue;
            }

            if (!person.IsDead && person.CurrentOrders is { Count: > 0 } orders)
            {
                foreach (var order in orders)
                {
                    if (order.ManualPriority > 0 && order.Option == "shutdown" && order.TargetItemComponent is Reactor reactor)
                    {
                        ShutdownOrders.Add(reactor);
                    }
                }
            }

            if (observed.Add(person))
            {
                person.OnDeath += onDeath;
            }

            var position = person.WorldPosition;
            Characters.Add(person, position.X, position.Y);
        }
    }

    public void IndexEquipment()
    {
        Equipment.Clear();
        Reactors.Clear();
        foreach (Item item in Item.RepairableItems)
        {
            if (!item.Removed && item.ParentInventory == null)
            {
                var position = item.WorldPosition;
                Equipment.Add(item, position.X, position.Y);

                if (item.GetComponent<Reactor>() is { } reactor)
                {
                    Reactors.Add(reactor);
                }
            }
        }
    }

    public void Clear()
    {
        Characters.Clear();
        Equipment.Clear();
        Reactors.Clear();
        ShutdownOrders.Clear();
        ReactorOperators.Clear();
    }
}

internal sealed class CrewScene(AICharacter observer, CrewIndex index)
{
    private readonly List<Character> people = new();
    private readonly List<Item> items = new();
    private readonly List<Hull> rooms = new();
    private readonly List<Gap> gaps = new();
    private readonly List<Order> received = new();
    private Submarine? surveyed;

    public Dictionary<Hull, ulong?> LastVisit { get; } = new();
    public ulong? RepairSearch { get; set; }
    public HashSet<Item> Repaired { get; } = new();
    public List<Character> People => people;
    public List<Item> Items => items;
    public List<Hull> Rooms => rooms;
    public List<Gap> Gaps => gaps;
    public List<Order> Orders => received;
    public IReadOnlyList<Reactor> Reactors => index.Reactors;
    public IReadOnlySet<Reactor> ShutdownOrders => index.ShutdownOrders;

    public static bool Aware(Character observer) => !observer.Removed && observer.Enabled && !observer.IsDead &&
        !observer.IsUnconscious && !observer.IsIncapacitated && observer.CharacterHealth.Stun <= 0f;

    public static bool Visible(Character observer, ISpatialEntity target)
    {
        if (!Aware(observer) || target is Entity { Removed: true })
        {
            return false;
        }
        if (observer == target)
        {
            return true;
        }
        if (target is Character { Enabled: false } or Character { InvisibleTimer: > 0 } or Character { InDetectable: true })
        {
            return false;
        }
        if (target is Item item && item.ParentInventory != null)
        {
            return item.GetRootInventoryOwner() == observer || item.ParentInventory == observer.SelectedItem?.OwnInventory;
        }
        if (!Perception.WithinSight(Vector2.DistanceSquared(observer.WorldPosition, target.WorldPosition),
            observer.InWater || target is Character { InWater: true }, observer.ObstructVisionAmount))
        {
            return false;
        }
        if (target is Gap { ConnectedWall: { } wall } gap && gap.Submarine == observer.Submarine)
        {
            var hit = Submarine.CheckVisibility(observer.SimPosition, gap.SimPosition);
            return hit == null || hit.UserData == wall;
        }

        return target is Character person && person != observer
            ? ISpatialEntity.IsCharacterVisible(person, observer, seeThroughWindows: false)
            : ISpatialEntity.CheckVisibility(target, observer, seeThroughWindows: false);
    }

    public static float Hear(Character listener, Character speaker, Medium via)
    {
        if (!Aware(listener) || !Aware(speaker) || speaker == listener || !speaker.CanSpeak || speaker.SpeechImpediment >= 100f)
        {
            return 0f;
        }

        float masking = 0f;
        if (listener.CurrentHull is { } room)
        {
            if (room.FireSources.Count != 0)
            {
                masking += 0.07f;
            }
            foreach (Gap gap in room.ConnectedGaps)
            {
                if (gap.Open > 0 && gap.LerpedFlowForce.LengthSquared() > 1f)
                {
                    masking += 0.05f;
                    break;
                }
            }
        }
        float impairment = listener.LowPassMultiplier * 0.3f;
        if (via == Medium.Radio)
        {
            if (!ChatMessage.CanUseRadio(speaker, out var radio) || listener.Inventory == null)
            {
                return 0f;
            }

            foreach (Item item in listener.Inventory.AllItems)
            {
                if (item.GetComponent<WifiComponent>() is { LinkToChat: true } receiver && listener.HasEquippedItem(item) &&
                    receiver.CanReceive(radio))
                {
                    float radioLoss = ChatMessage.GetGarbleAmount(item, radio.Item, radio.Range, 0f);
                    return Perception.Radio(radio.CanTransmit(), true, radioLoss, impairment + speaker.SpeechImpediment / 100f, masking);
                }
            }
            return 0f;
        }
        if (via != Medium.Voice)
        {
            return 0f;
        }
        float range = ChatMessage.SpeakRange * (1f - speaker.SpeechImpediment / 100f);
        float distance = Vector2.Distance(listener.WorldPosition, speaker.WorldPosition);
        if (distance > range * 0.3f)
        {
            return 0f;
        }
        float path = distance;
        if (listener.CurrentHull != speaker.CurrentHull)
        {
            if (listener.CurrentHull == null || speaker.CurrentHull == null)
            {
                return 0f;
            }
            path = listener.CurrentHull.GetApproximateDistance(listener.WorldPosition, speaker.WorldPosition,
                speaker.CurrentHull, range * 0.3f);
        }
        else if (!ISpatialEntity.CheckVisibility(speaker, listener, seeThroughWindows: false))
        {
            return 0f;
        }
        float loss = ChatMessage.GetGarbleAmount(listener, speaker, range, 3f);
        return Perception.Local(loss, path / range, path < float.MaxValue, impairment, masking, listener.InWater || speaker.InWater);
    }

    public void RefreshPeople()
    {
        var position = observer.WorldPosition;
        index.Characters.Near(position.X, position.Y, people);
        int count = 0;
        for (int i = 0; i < people.Count; ++i)
        {
            var other = people[i];
            if (other != observer && Visible(observer, other))
            {
                people[count++] = other;
            }
        }
        people.RemoveRange(count, people.Count - count);
    }

    public void RefreshWork(FlyCrewController controller, ulong update)
    {
        var position = observer.WorldPosition;
        index.Equipment.Near(position.X, position.Y, items);
        rooms.Clear();
        gaps.Clear();

        if (observer.Submarine != surveyed)
        {
            surveyed = observer.Submarine;
            LastVisit.Clear();
            Repaired.Clear();
            RepairSearch = observer.IsMechanic || observer.IsEngineer ? update : null;
        }

        if (observer.CurrentHull is { } room)
        {
            rooms.Add(room);
            LastVisit[room] = update;

            foreach (Gap gap in room.ConnectedGaps)
            {
                if (gap.Removed || !Perception.WithinSight(Vector2.DistanceSquared(observer.WorldPosition, gap.WorldPosition),
                    observer.InWater, observer.ObstructVisionAmount))
                {
                    continue;
                }

                if (gap.ConnectedWall != null && gap.Open > 0f && Visible(observer, gap))
                {
                    gaps.Add(gap);
                }

                if (gap.ConnectedDoor is { } door ? !Visible(observer, door.Item) : !Visible(observer, gap))
                {
                    continue;
                }

                foreach (var entry in gap.linkedTo)
                {
                    if (entry is not Hull neighbor || neighbor == room)
                    {
                        continue;
                    }

                    if (!rooms.Contains(neighbor))
                    {
                        rooms.Add(neighbor);
                    }

                    if (neighbor.Submarine != surveyed || LastVisit.ContainsKey(neighbor))
                    {
                        continue;
                    }

                    if (gap.ConnectedDoor is { } entrance ? controller.PathSteering.CanAccessDoor(entrance) :
                        gap.Open >= 1f && gap.Size >= controller.MinGapSize)
                    {
                        LastVisit.Add(neighbor, null);
                    }
                }
            }
        }
    }

    public void Listen()
    {
        received.Clear();
        if (observer.CurrentOrders is not { Count: > 0 } orders || !Aware(observer))
        {
            return;
        }

        foreach (Order order in orders)
        {
            if (order is { ManualPriority: > 0 })
            {
                received.Add(order);
            }
        }
    }

    public bool SpecialistNear(ISpatialEntity target, string skill)
    {
        foreach (var other in people)
        {
            if (other.TeamID != observer.TeamID || !Aware(other) || other.SelectedItem != null ||
                other.SelectedCharacter != null || other.IsClimbing || other.IsKeyDown(InputType.Aim))
            {
                continue;
            }

            bool specialist = skill switch
            {
                "mechanical" => other.IsMechanic,
                "medical" => other.IsMedic,
                "weapons" => other.IsSecurity,
                _ => other.IsEngineer
            };

            if (specialist && Visible(observer, other) && Vector2.DistanceSquared(other.WorldPosition, target.WorldPosition) < 600f * 600f)
            {
                return true;
            }
        }

        return false;
    }

    public bool Occupied(CrewGoal goal)
    {
        if (goal.Task is not (CrewTask.Repair or CrewTask.Leak or CrewTask.Fetch or CrewTask.Operate or CrewTask.Shutdown or CrewTask.Rescue or CrewTask.Check))
        {
            return false;
        }

        if (goal is { ReactorWork: true, Target: Item station } && goal.Order?.Option != "shutdown" &&
            index.ReactorOperators.TryGetValue(station, out var engineer) && engineer != observer && Aware(engineer))
        {
            return true;
        }

        if (goal.Target is Item target && Visible(observer, target))
        {
            foreach (var component in target.Repairables)
            {
                if (component.CurrentFixer is { } fixer && fixer != observer && Visible(observer, fixer))
                {
                    return true;
                }
            }
        }
        foreach (Character other in people)
        {
            if (other.TeamID != observer.TeamID || !Aware(other) || !Visible(observer, other))
            {
                continue;
            }
            bool engaged = goal.Target switch
            {
                Item item => other.SelectedItem == item && (goal.Task != CrewTask.Repair || other.IsPlayer),
                Character patient => other.SelectedCharacter == patient,
                Gap gap => other.IsKeyDown(InputType.Shoot) && Vector2.DistanceSquared(other.WorldPosition, gap.WorldPosition) < 200f * 200f &&
                    other.HeldItems is { } tools && System.Linq.Enumerable.Any(tools, tool => tool.GetComponent<RepairTool>() != null),
                _ => false
            };
            if (engaged)
            {
                return true;
            }
        }
        return false;
    }
}
