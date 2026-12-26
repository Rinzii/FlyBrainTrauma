using System;
using System.Collections.Generic;
using System.Linq;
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
    public readonly List<(Item Station, Turret Gun)> Guns = new();
    public readonly List<Item> Loaders = new();
    public readonly List<Item> Suits = new();
    public readonly HashSet<Hull> PumpRooms = new();
    public readonly List<(Gap Hole, double Until, bool Bitten)> Strikes = new();
    public readonly List<Item> Weapons = new();
    public readonly List<Item> Adrift = new();
    public readonly List<Item> Partials = new();
    public readonly Muster Muster = new();
    public readonly CrewBids Bids = new();
    public readonly Dictionary<Character, float> Alarms = new();
    public readonly Dictionary<PowerContainer, float> ChargeRates = new();
    public readonly List<Steering> Helms = new();
    public readonly Dictionary<Steering, Voyage> Voyages = new();
    public readonly Dictionary<Steering, (Bearing Bearing, Vector2 Place)> Berths = new();
    private const double MeltingSeconds = 20;
    private const double AbsentSeconds = 0.5;
    private PathFinder? charts;
    private readonly Dictionary<Reactor, double> critical = new();
    private const int GunSurveys = 40;
    private const double ThreatSeconds = 8;
    private const double StrikeSeconds = 1;
    private const float StrikeSize = 0.05f;
    private const float BiteRange = 700f;
    private const double UntouchedSeconds = 120;
    private const float Nudge = 50f;
    private static readonly Identifier Crate = "crate".ToIdentifier();
    private static readonly Identifier CrateRack = "cargocontainer".ToIdentifier();
    private static readonly Identifier SuitRack = "divingsuitcontainer".ToIdentifier();
    private readonly Dictionary<Item, (Vector2 Place, double Since)> resting = new();
    private readonly Dictionary<Turret, double> besieged = new();
    private readonly Dictionary<Gap, float> holes = new();
    private int surveys;

    public bool Foresight { get; set; } = true;
    public bool Leisure { get; set; }
    public readonly List<Item> Props = new();
    public Submarine? Port { get; private set; }
    public Hull? Trouble { get; private set; }

    public bool Besieged(Turret gun) => besieged.TryGetValue(gun, out double until) && Timing.TotalTime < until;
    public bool Melting(Reactor reactor) => critical.TryGetValue(reactor, out double since) && Timing.TotalTime - since >= MeltingSeconds;

    public PathFinder Charts => charts ??= new PathFinder(WayPoint.WayPointList, false) { GetNodePenalty = Helm.Toll };

    public void Relieve(Steering helm)
    {
        if (!Voyages.Remove(helm, out var voyage) || helm.Item.Removed || helm.AutoPilot || Helm.Hand(helm) is { } hand && hand != voyage.Captain)
        {
            return;
        }

        switch (voyage.Bearing)
        {
            case Bearing.End:
                helm.SetDestinationLevelEnd();
                break;
            case Bearing.Start:
                helm.SetDestinationLevelStart();
                break;
            default:
                helm.AutoPilot = true;
                helm.PosToMaintain = voyage.Post;
                break;
        }

        GameLink.Sync(helm);
    }

    public void Relieve(Character captain)
    {
        foreach (var (helm, voyage) in Voyages)
        {
            if (voyage.Captain == captain)
            {
                Relieve(helm);
            }
        }
    }

    public void Update(HashSet<Character> observed, Character.OnDeathHandler onDeath)
    {
        foreach (var (helm, voyage) in Voyages)
        {
            if (Timing.TotalTime - voyage.Steered > AbsentSeconds)
            {
                Relieve(helm);
            }
        }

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

            if (person is { IsInAggressiveState: true, CurrentHull: null, Enabled: true, IsDead: false } monster)
            {
                Alert(monster);
            }
        }
    }

    private void Alert(Character monster)
    {
        foreach (var (_, gun) in Guns)
        {
            if (!gun.Item.Removed && gun.Item.Submarine?.TeamID != monster.TeamID && monster.Params.AITurretPriority > 0f &&
                Vector2.DistanceSquared(monster.WorldPosition, gun.Item.WorldPosition) < gun.AIRange * gun.AIRange &&
                gun.IsWithinAimingRadius(monster.WorldPosition))
            {
                besieged[gun] = Timing.TotalTime + ThreatSeconds;
            }
        }
    }

    private void SurveyGuns()
    {
        Guns.Clear();
        Loaders.Clear();
        var weapons = OrderPrefab.Prefabs["operateweapons"];
        foreach (Item item in weapons.GetMatchingItems(Submarine.MainSub, mustBelongToPlayerSubOrOutpost: true))
        {
            if (item.GetComponent<Turret>() is not { } gun)
            {
                continue;
            }

            if (item.FindController(weapons.ControllerTags) is { } controls)
            {
                Guns.Add((controls.Item, gun));
            }

            AddLoader(item);
            foreach (var link in item.linkedTo)
            {
                if (link is Item loader)
                {
                    AddLoader(loader);
                }
            }
        }
    }

    private void SurveyProps()
    {
        Props.Clear();
        if (!Leisure)
        {
            return;
        }

        foreach (Item item in Item.ItemList)
        {
            if (item.Submarine == Submarine.MainSub && Prop.Of(item.Prefab).Allowed)
            {
                Props.Add(item);
            }
        }
    }

    private void SurveySuits()
    {
        Suits.Clear();
        Weapons.Clear();
        foreach (Item item in Item.ItemList)
        {
            if (item.Submarine != Submarine.MainSub)
            {
                continue;
            }

            if (item.HasTag(Tags.HeavyDivingGear))
            {
                Suits.Add(item);
            }
            else if (Arms.Is(item))
            {
                Weapons.Add(item);
            }
        }
    }

    private void SurveyAdrift()
    {
        Adrift.Clear();
        Partials.Clear();
        Partials.AddRange(Item.ItemList.Where(static item => item.Submarine == Submarine.MainSub && Merge.Partial(item)));
        var loose = Item.ItemList.Where(static item => item.Submarine == Submarine.MainSub && item.ParentInventory == null &&
            (item.HasTag(Crate) || item.HasTag(Tags.HeavyDivingGear))).ToList();
        foreach (Item moved in resting.Keys.Except(loose).ToList())
        {
            resting.Remove(moved);
        }

        foreach (Item load in loose)
        {
            var home = load.HasTag(Crate) ? CrateRack : SuitRack;
            if (!resting.TryGetValue(load, out var rest) || Vector2.DistanceSquared(rest.Place, load.Position) > Nudge * Nudge ||
                Character.CharacterList.Exists(person => person.SelectedItem == load))
            {
                resting[load] = (load.Position, Timing.TotalTime);
            }
            else if (Timing.TotalTime - rest.Since >= UntouchedSeconds && Item.ContainerItems.Any(rack => rack.Submarine == load.Submarine &&
                rack.HasTag(home) && rack.GetComponent<ItemContainer>()?.Inventory.CanBePut(load) == true))
            {
                Adrift.Add(load);
            }
        }
    }

    private static bool Bitten(Gap hole) => Character.CharacterList.Exists(beast => beast is { IsHuman: false, IsPet: false, IsDead: false, Enabled: true } &&
        beast.TeamID != hole.Submarine.TeamID && Vector2.DistanceSquared(beast.WorldPosition, hole.WorldPosition) < BiteRange * BiteRange);

    private void IndexStrikes()
    {
        Strikes.RemoveAll(strike => strike.Until <= Timing.TotalTime);
        foreach (Gap gap in Gap.GapList)
        {
            if (gap.ConnectedWall == null || gap.IsRoomToRoom || gap.Submarine?.Info is not { IsPlayer: true })
            {
                continue;
            }

            float known = holes.GetValueOrDefault(gap);
            if (gap.Open > known + StrikeSize)
            {
                Strikes.Add((gap, Timing.TotalTime + StrikeSeconds, Bitten(gap)));
                holes[gap] = gap.Open;
            }
            else if (gap.Open < known)
            {
                holes[gap] = gap.Open;
            }
        }
    }

    private void AddLoader(Item loader)
    {
        if (loader.HasTag(Tags.TurretAmmoSource) && !Loaders.Contains(loader))
        {
            Loaders.Add(loader);
        }
    }

    public void IndexEquipment()
    {
        if (surveys++ % GunSurveys == 0)
        {
            SurveyGuns();
            SurveySuits();
            SurveyAdrift();
            SurveyProps();
        }

        Port = Shore.Port();
        Trouble = Port == null ? null : Shore.Trouble(Submarine.MainSub);
        IndexStrikes();
        Equipment.Clear();
        Reactors.Clear();
        Helms.Clear();
        PumpRooms.Clear();
        foreach (Item item in Item.RepairableItems)
        {
            if (!item.Removed && item.ParentInventory == null)
            {
                var position = item.WorldPosition;
                Equipment.Add(item, position.X, position.Y);

                if (item.CurrentHull is { IsWetRoom: true } tank && item.GetComponent<Pump>() != null)
                {
                    PumpRooms.Add(tank);
                }

                if (item.GetComponent<Steering>() is { } helm)
                {
                    Helms.Add(helm);
                }

                if (item.GetComponent<Reactor>() is { } reactor)
                {
                    Reactors.Add(reactor);
                    if (!reactor.TemperatureCritical)
                    {
                        critical.Remove(reactor);
                    }
                    else
                    {
                        critical.TryAdd(reactor, Timing.TotalTime);
                    }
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
        Guns.Clear();
        Loaders.Clear();
        Suits.Clear();
        Weapons.Clear();
        Adrift.Clear();
        Partials.Clear();
        resting.Clear();
        Muster.Clear();
        PumpRooms.Clear();
        Strikes.Clear();
        Bids.Clear();
        Alarms.Clear();
        ChargeRates.Clear();
        Helms.Clear();
        Voyages.Clear();
        Berths.Clear();
        charts = null;
        critical.Clear();
        besieged.Clear();
        holes.Clear();
        surveys = 0;
    }
}

internal sealed class CrewScene(AICharacter observer, CrewIndex index)
{
    private readonly List<Character> people = new();
    private readonly List<Item> items = new();
    private const float BerthReach = 5000f;
    private const float HandoverRange = 150f;
    private const ulong WarnUpdates = 1200;
    private const ulong StrikeUpdates = 3600;
    private const float ImpactRange = 2000f;
    private const float SubmergedPercent = 40f;
    private const float Breach = (Structure.SmallGapOpenness + Structure.LargeGapOpenness) / 2f;
    private readonly List<Hull> rooms = new();
    private readonly List<Gap> gaps = new();
    private readonly List<Order> received = new();
    private readonly Dictionary<Hull, float> routes = new();
    private readonly Queue<Hull> frontier = new();
    private readonly HashSet<Post> reachable = new();
    private readonly List<Character> heard = new();
    private Submarine? surveyed;
    private ulong refreshed;
    private ulong floodUntil;

    public Dictionary<Hull, ulong?> LastVisit { get; } = new();
    public ulong? RepairSearch { get; set; }
    public HashSet<Item> Repaired { get; } = new();
    public HashSet<Item> Leftovers { get; } = new();
    public double RodsGoneUntil { get; set; }
    public HashSet<Hull> Shunned { get; } = new();
    public HashSet<Hull> Flooded { get; } = new();
    public HashSet<Hull> Submerged { get; } = new();
    public HashSet<Hull> Burning { get; } = new();
    public HashSet<Hull> Overgrown { get; } = new();
    public Dictionary<Hull, ulong> Struck { get; } = new();
    public HashSet<Hull> Casualties { get; } = new();
    public HashSet<Hull> Intrusions { get; } = new();
    public IReadOnlyDictionary<Hull, float> Routes => routes;
    public bool Breached => gaps.Exists(gap => !gap.IsRoomToRoom && gap.Open > Breach);
    public bool Threatened => Flooded.Count > 0 || Breached || refreshed < floodUntil;
    public Dictionary<Hull, ulong> Warned { get; } = new();
    public bool Avoids(Hull room) => Shunned.Contains(room) || Warned.ContainsKey(room);
    public void Warn(Hull room) => Warned[room] = refreshed + WarnUpdates;
    public List<Character> People => people;
    public List<Item> Items => items;
    public List<Hull> Rooms => rooms;
    public List<Gap> Gaps => gaps;
    public List<Order> Orders => received;
    public IReadOnlyList<Reactor> Reactors => index.Reactors;
    public IReadOnlySet<Reactor> ShutdownOrders => index.ShutdownOrders;
    public IReadOnlyList<(Item Station, Turret Gun)> Guns => index.Guns;
    public IReadOnlyList<Item> Loaders => index.Loaders;
    public IReadOnlyList<Item> Props => index.Props;
    public bool Leisure => index.Leisure;
    public Submarine? Port => index.Port;
    public Hull? Trouble => index.Trouble;
    public ulong? LastCrossing { get; private set; }
    public IReadOnlyList<Item> Suits => index.Suits;
    public IReadOnlyList<Item> Weapons => index.Weapons;
    public IReadOnlyList<Item> Adrift => index.Adrift;
    public IReadOnlyList<Item> Partials => index.Partials;
    public Muster Muster => index.Muster;
    public List<Character> Heard => heard;
    public bool Menaced { get; set; }
    public int UnsuitedWelders { get; private set; }
    public IReadOnlySet<Hull> PumpRooms => index.PumpRooms;
    public Dictionary<PowerContainer, float> ChargeRates => index.ChargeRates;
    public IReadOnlyList<Steering> Helms => index.Helms;
    public IReadOnlyDictionary<Steering, Voyage> Voyages => index.Voyages;
    public PathFinder Charts => index.Charts;
    public void Relieve(Steering helm) => index.Relieve(helm);
    public Voyage Embark(Steering helm, Voyage voyage) => index.Voyages[helm] = voyage;
    public void Arrive(Steering helm, Bearing bearing) => index.Berths[helm] = (bearing, helm.ControlledSub.WorldPosition);
    public bool Berthed(Steering helm, Bearing bearing) => index.Berths.TryGetValue(helm, out var berth) && berth.Bearing == bearing &&
        helm.ControlledSub is { } ship && Vector2.DistanceSquared(ship.WorldPosition, berth.Place) < BerthReach * BerthReach;
    public bool Besieged(Turret gun) => index.Besieged(gun);
    public bool Melting(Reactor reactor) => index.Melting(reactor);

    public static bool Aware(Character observer) => !observer.Removed && observer.Enabled && !observer.IsDead &&
        !observer.IsUnconscious && !observer.IsIncapacitated && observer.CharacterHealth.Stun <= 0f;

    public static bool Dazed(Character observer) => !observer.Removed && observer.Enabled && !observer.IsDead &&
        !observer.IsIncapacitated && observer.CharacterHealth.Stun > 0f;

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

    public static bool Notices(Character observer, Gap leak) => Visible(observer, leak) ||
        leak is { Removed: false, IsRoomToRoom: false } && Aware(observer) && Borders(observer.CurrentHull, leak);

    public static bool Borders(Hull? room, Gap leak) => room != null &&
        leak.linkedTo.Exists(entry => entry is Hull section && (section == room || Joined(room, section)));

    private static bool Joined(Hull room, Hull section)
    {
        foreach (Gap gap in room.ConnectedGaps)
        {
            if (gap is { Removed: false, IsRoomToRoom: true, ConnectedDoor: null, ConnectedWall: null, Open: >= 1f } && gap.linkedTo.Contains(section))
            {
                return true;
            }
        }

        return false;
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
        float impairment = Perception.Muffling(listener.LowPassMultiplier);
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

    public bool OnCall(Post post) => reachable.Contains(post);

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
        refreshed = update;
        var position = observer.WorldPosition;
        index.Equipment.Near(position.X, position.Y, items);
        rooms.Clear();
        gaps.Clear();
        Collect(controller.ObjectiveManager.Objectives);
        reachable.Clear();
        heard.Clear();
        UnsuitedWelders = 0;
        foreach (Character peer in Character.CharacterList)
        {
            if (peer.TeamID != observer.TeamID || !peer.IsHuman || !Hears(peer))
            {
                continue;
            }

            heard.Add(peer);
            reachable.Add(CrewSenses.Station(peer));
            if (CrewSenses.Welder(peer) && !HumanAIController.HasDivingSuit(peer))
            {
                ++UnsuitedWelders;
            }
        }

        if (observer.Submarine != surveyed)
        {
            surveyed = observer.Submarine;
            LastVisit.Clear();
            Shunned.Clear();
            Flooded.Clear();
            Submerged.Clear();
            Burning.Clear();
            Overgrown.Clear();
            Warned.Clear();
            Struck.Clear();
            floodUntil = 0;
            Repaired.Clear();
            LastCrossing = update;
            RepairSearch = (observer.IsMechanic || observer.IsEngineer) && !controller.Ashore ? update : null;
        }

        if (observer.CurrentHull is { } room)
        {
            rooms.Add(room);
            LastVisit[room] = update;

            foreach (Gap gap in room.ConnectedGaps)
            {
                SpotLeak(gap);
                if (gap is { Removed: false, IsRoomToRoom: true } && gap.FlowTargetHull == room && gap.LerpedFlowForce.LengthSquared() > 1f)
                {
                    foreach (var entry in gap.linkedTo)
                    {
                        if (entry is Hull { IsWetRoom: false } source && source != room)
                        {
                            Flooded.Add(source);
                        }
                    }
                }

                if (gap.Removed || !Perception.WithinSight(Vector2.DistanceSquared(observer.WorldPosition, gap.WorldPosition),
                    observer.InWater, observer.ObstructVisionAmount))
                {
                    continue;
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

                    foreach (Gap leak in neighbor.ConnectedGaps)
                    {
                        SpotLeak(leak);
                    }

                    if (!rooms.Contains(neighbor))
                    {
                        rooms.Add(neighbor);
                    }

                    if (neighbor.Submarine != surveyed || LastVisit.ContainsKey(neighbor))
                    {
                        continue;
                    }

                    if (Passable(controller, gap))
                    {
                        LastVisit.Add(neighbor, null);
                    }
                }
            }
        }

        foreach (var (reported, until) in Warned)
        {
            if (until <= update)
            {
                Warned.Remove(reported);
            }
        }

        Burning.RemoveWhere(room => room.Removed || room.FireSources.Count == 0);
        if (CrewSenses.Scorching(observer) is { } ablaze)
        {
            Shunned.Add(ablaze);
            Burning.Add(ablaze);
        }

        Overgrown.RemoveWhere(room => room.Removed || rooms.Contains(room));
        foreach (Hull seen in rooms)
        {
            if (CrewSenses.Overgrown(observer, seen))
            {
                Overgrown.Add(seen);
                if (CrewSenses.VineSource(observer, seen) is { } source && !rooms.Contains(source))
                {
                    Overgrown.Add(source);
                }
            }

            if (!CrewSenses.Habitable(observer, this, seen))
            {
                Shunned.Add(seen);
            }
            else if (seen == observer.CurrentHull || seen.FireSources.Count == 0)
            {
                Shunned.Remove(seen);
                Warned.Remove(seen);
            }

            if (CrewSenses.VisibleFire(observer, seen) > 0f)
            {
                Burning.Add(seen);
            }

            if (CrewSenses.Flooded(seen))
            {
                Flooded.Add(seen);
            }
            else
            {
                Flooded.Remove(seen);
            }

            if (seen.WaterPercentage > SubmergedPercent || seen.LethalPressure > 0f)
            {
                Submerged.Add(seen);
            }
            else
            {
                Submerged.Remove(seen);
            }
        }

        HearStrikes(update);
        Route(controller);
    }

    private static bool Passable(FlyCrewController controller, Gap gap) => gap.ConnectedDoor is { } door
        ? controller.PathSteering.CanAccessDoor(door) : gap.Open >= 1f && gap.Size >= controller.MinGapSize;

    private void HearStrikes(ulong update)
    {
        foreach (var (reported, until) in Struck)
        {
            if (until <= update || reported.Removed || reported == observer.CurrentHull)
            {
                Struck.Remove(reported);
            }
        }

        if (observer.CurrentHull is not { } room || !Aware(observer))
        {
            return;
        }

        foreach (var (hole, _, bitten) in index.Strikes)
        {
            if (hole.Removed || hole.Submarine != observer.Submarine || hole.FlowTargetHull is not { } source ||
                room.GetApproximateDistance(observer.WorldPosition, hole.WorldPosition, source, ImpactRange, distanceMultiplierPerClosedDoor: 2f) > ImpactRange)
            {
                continue;
            }

            if (source != room)
            {
                Struck[source] = update + StrikeUpdates;
            }

            if (bitten && observer.IsOnPlayerTeam)
            {
                Muster.Breach(observer, source);
            }

            if (hole.Open > Breach)
            {
                floodUntil = update + StrikeUpdates;
            }
        }
    }

    private void Collect(List<AIObjective> chores)
    {
        Leftovers.RemoveWhere(item => item.Removed || item.ParentInventory != null && item.ParentInventory != observer.Inventory);
        for (int i = chores.Count - 1; i >= 0; --i)
        {
            if (chores[i] is AIObjectiveCleanupItem chore)
            {
                Leftovers.Add(chore.item);
                chores.RemoveAt(i);
            }
        }
    }

    private void Route(FlyCrewController controller)
    {
        routes.Clear();
        if (observer.CurrentHull is not { } start)
        {
            return;
        }

        bool dry = !observer.IsProtectedFromPressure;
        routes[start] = 0f;
        frontier.Enqueue(start);
        while (frontier.TryDequeue(out Hull? here))
        {
            if (here != start && Burning.Contains(here))
            {
                continue;
            }

            foreach (Gap gap in here.ConnectedGaps)
            {
                if (gap is not { Removed: false, IsRoomToRoom: true } || !Passable(controller, gap))
                {
                    continue;
                }

                foreach (var entry in gap.linkedTo)
                {
                    if (entry is not Hull next || next == here || !LastVisit.ContainsKey(next) || dry && Submerged.Contains(next))
                    {
                        continue;
                    }

                    float length = routes[here] + Vector2.Distance(here.WorldPosition, next.WorldPosition);
                    if (length < routes.GetValueOrDefault(next, float.MaxValue))
                    {
                        routes[next] = length;
                        frontier.Enqueue(next);
                    }
                }
            }
        }
    }

    private void SpotLeak(Gap gap)
    {
        if (gap.ConnectedWall != null && gap.Open > 0f && !gaps.Contains(gap) && Notices(observer, gap))
        {
            gaps.Add(gap);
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

    public bool Hears(Character speaker) =>
        Hear(observer, speaker, Medium.Voice) > 0f || Hear(observer, speaker, Medium.Radio) > 0f;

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
        if (!goal.Exclusive)
        {
            return false;
        }

        if (goal is { Task: CrewTask.Defend, Target: Item periscope } &&
            periscope.GetComponent<Controller>()?.User is { } gunner && gunner != observer && Aware(gunner) &&
            (!observer.IsSecurity || gunner.IsSecurity || gunner.IsPlayer))
        {
            return true;
        }

        if (goal.Task == CrewTask.Defend && !observer.IsSecurity && Character.CharacterList.Exists(peer => peer.IsSecurity && peer.TeamID == observer.TeamID &&
            Aware(peer) && peer.AIController is FlyCrewController guard && guard.Gun == goal.Target &&
            Vector2.DistanceSquared(peer.WorldPosition, goal.Target.WorldPosition) < HandoverRange * HandoverRange))
        {
            return true;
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
                Character patient => other.SelectedCharacter == patient ? other.IsPlayer || other.IsMedic || !observer.IsMedic
                    : other != patient && other.IsMedic && !observer.IsMedic && other.CanInteractWith(patient),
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
