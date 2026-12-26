using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace FlyBrainTrauma;

internal sealed class SceneTest(Action<string> log)
{
    private const float PollSeconds = 0.5f;
    private const float Down = -8f;

    private enum Outcome
    {
        Open,
        Solved,
        Lost
    }

    private sealed class Trouble(string name, Func<Outcome> check, Action undo)
    {
        public string Name => name;
        public Outcome Result { get; private set; }
        public float Seconds { get; private set; }

        public void Poll(float elapsed)
        {
            if (Result == Outcome.Open && check() is not Outcome.Open and var result)
            {
                Result = result;
                Seconds = elapsed;
            }
        }

        public void Undo() => undo();
    }

    private static readonly (string Name, string About)[] Scenarios =
    [
        ("disaster", "breaches, a fire, intruders, no power, broken junction boxes and the whole crew hurt"),
        ("flood", "three rooms holed, starting with the most crowded one"),
        ("fire", "fires in the two most crowded rooms"),
        ("attack", "three crawlers loose inside"),
        ("growth", "ballast flora spreading from a ballast pump"),
        ("wounded", "half the crew knocked out, the rest bleeding"),
        ("blackout", "reactor off and four junction boxes broken"),
        ("overheat", "reactor running away at full heat"),
        ("pumps", "every ballast pump broken")
    ];

    private readonly List<Trouble> troubles = new();
    private AICharacter[] crew = [];
    private Submarine? ship;
    private string scene = "";
    private float elapsed;
    private float pollIn;
    private bool reported;

    private static string Help => "fbt test scene <scenario>, status, undo\n" + string.Join("\n", Scenarios.Select(entry => $"  {entry.Name}: {entry.About}"));

    public string Run(string[] args, IEnumerable<AICharacter> bound)
    {
        string action = args.Length == 0 ? "" : args[0].ToLowerInvariant();
        return action switch
        {
            "scene" when args.Length == 2 => Start(args[1].ToLowerInvariant(), bound.ToHashSet()),
            "status" when args.Length == 1 => Report(),
            "undo" when args.Length == 1 => Undo(),
            _ => Help
        };
    }

    public void Clear()
    {
        troubles.Clear();
        crew = [];
        ship = null;
        scene = "";
    }

    public void Update(float deltaTime)
    {
        if (troubles.Count == 0)
        {
            return;
        }

        elapsed += deltaTime;
        pollIn -= deltaTime;
        if (pollIn > 0f)
        {
            return;
        }

        pollIn = PollSeconds;
        foreach (var trouble in troubles)
        {
            trouble.Poll(elapsed);
        }

        if (!reported && troubles.TrueForAll(trouble => trouble.Result != Outcome.Open))
        {
            reported = true;
            log(Report());
        }
    }

    private string Start(string name, HashSet<AICharacter> bound)
    {
        if (!Scenarios.Any(entry => entry.Name == name))
        {
            return Help;
        }

        if (GameMain.GameSession is not { IsRunning: true, RoundEnding: false } session)
        {
            return "Start a round first.";
        }

        if (troubles.Exists(trouble => trouble.Result == Outcome.Open))
        {
            return $"The {scene} scene is still going. Use fbt test undo first.\n{Report()}";
        }

        var aboard = FlyCrew.Candidates().Where(bot => bot.Submarine == Submarine.MainSub && bot.CurrentHull != null).ToArray();
        if (Submarine.MainSub is not { } sub || aboard.Length == 0)
        {
            return "No crew bots are aboard the submarine.";
        }

        Clear();
        ship = sub;
        crew = aboard;
        scene = name;
        elapsed = 0f;
        pollIn = PollSeconds;
        reported = false;

        var rooms = Hull.HullList.Where(room => room.Submarine == sub && !room.IsWetRoom)
            .OrderByDescending(room => crew.Count(bot => bot.CurrentHull == room)).ThenByDescending(room => room.Volume).ToList();
        switch (name)
        {
            case "disaster":
                Breach(rooms, 2);
                Breach(rooms, 2);
                Ignite(rooms, 2);
                Invade(rooms, 2);
                CutPower();
                Sabotage(2);
                Injure(1);
                break;
            case "flood":
                Breach(rooms, 2);
                Breach(rooms, 2);
                Breach(rooms, 2);
                break;
            case "fire":
                Ignite(rooms, 3);
                Ignite(rooms, 3);
                break;
            case "attack":
                Invade(rooms, 3);
                break;
            case "growth":
                Infest(150);
                break;
            case "wounded":
                Injure(crew.Length / 2);
                break;
            case "blackout":
                CutPower();
                Sabotage(4);
                break;
            case "overheat":
                Overheat();
                break;
            case "pumps":
                foreach (Item pump in Item.RepairableItems.Where(item => item.Submarine == ship && !item.Removed && item.HasTag(Tags.Ballast) &&
                    item.GetComponent<Pump>() != null).ToArray())
                {
                    Break(pump, 0f);
                }

                break;
        }

        if (troubles.Count == 0)
        {
            Clear();
            return "Nothing changed. This submarine has nowhere to stage that scene.";
        }

        int minds = crew.Count(bound.Contains);
        string warning = session.GameMode is CampaignMode ? "\nThis is a campaign, so damage and deaths can be saved." : "";
        string brains = minds == crew.Length ? "" : $"\nOnly {minds} of {crew.Length} crew bots have fly brains. Use fbt bind all for the rest.";
        return $"Started {scene} with {crew.Length} crew: {string.Join(", ", troubles.Select(trouble => trouble.Name))}.{brains}{warning}\nUse fbt test status to follow it or fbt test undo to clean up.";
    }

    private void Breach(List<Hull> rooms, int holes)
    {
        foreach (Hull room in rooms)
        {
            var opened = new List<(Structure Wall, int Section, float Before)>(holes);
            foreach (Structure wall in Structure.WallList.Where(wall => wall.Submarine == ship && wall.HasBody)
                .OrderBy(wall => Vector2.DistanceSquared(wall.WorldPosition, room.WorldPosition)))
            {
                for (int i = 0; i < wall.SectionCount && opened.Count < holes; ++i)
                {
                    if (wall.Sections[i].gap != null)
                    {
                        continue;
                    }

                    float before = wall.Sections[i].damage;
                    wall.SetDamage(i, wall.MaxHealth * 0.9f, createExplosionEffect: false);
                    if (wall.Sections[i].gap is { IsRoomToRoom: false } gap && gap.linkedTo.Contains(room))
                    {
                        opened.Add((wall, i, before));
                    }
                    else
                    {
                        wall.SetDamage(i, before);
                    }
                }

                if (opened.Count == holes)
                {
                    break;
                }
            }

            if (opened.Count == 0)
            {
                continue;
            }

            rooms.Remove(room);
            troubles.Add(new Trouble($"{opened.Count} holes in {Name(room)}",
                () => opened.TrueForAll(hole => hole.Wall.Removed || hole.Wall.Sections[hole.Section].gap is not { Open: > 0f }) ? Outcome.Solved : Outcome.Open,
                () =>
                {
                    foreach (var (wall, section, before) in opened)
                    {
                        if (!wall.Removed)
                        {
                            wall.SetDamage(section, before);
                        }
                    }
                }));
            return;
        }
    }

    private void Ignite(List<Hull> rooms, int fires)
    {
        var unsafeRooms = Item.ItemList.Where(item => item.Submarine == ship && !item.Removed && (item.HasTag("explosive".ToIdentifier()) || item.GetComponent<Reactor>() != null))
            .Select(item => item.CurrentHull).ToHashSet();
        if (rooms.Find(room => !unsafeRooms.Contains(room) && room.WaterPercentage < 5f) is not { } chosen)
        {
            return;
        }

        rooms.Remove(chosen);
        for (int i = 0; i < fires; ++i)
        {
            float across = chosen.Rect.Width * ((i + 1f) / (fires + 1f) - 0.5f);
            _ = new FireSource(chosen.WorldPosition + new Vector2(across, 0f), chosen);
        }

        if (troubles.Exists(trouble => trouble.Name == "fire"))
        {
            return;
        }

        troubles.Add(new Trouble("fire",
            () => Hull.HullList.TrueForAll(room => room.Submarine != ship || room.FireSources.Count == 0) ? Outcome.Solved : Outcome.Open,
            () =>
            {
                foreach (Hull room in Hull.HullList.Where(room => room.Submarine == ship))
                {
                    foreach (FireSource flames in room.FireSources.ToArray())
                    {
                        flames.Remove();
                    }
                }
            }));
    }

    private void Invade(List<Hull> rooms, int count)
    {
        var species = "crawler".ToIdentifier();
        if (rooms.Count == 0 || CharacterPrefab.FindBySpeciesName(species) == null)
        {
            return;
        }

        var intruders = new List<Character>(count);
        for (int i = 0; i < count; ++i)
        {
            Entity.Spawner.AddCharacterToSpawnQueue(species, rooms[i % rooms.Count].WorldPosition, intruders.Add);
        }

        troubles.Add(new Trouble($"{count} crawlers inside",
            () => intruders.Count == count && intruders.TrueForAll(intruder => intruder.Removed || intruder.IsDead) ? Outcome.Solved : Outcome.Open,
            () =>
            {
                foreach (Character intruder in intruders.Where(intruder => !intruder.Removed))
                {
                    Entity.Spawner.AddEntityToRemoveQueue(intruder);
                }
            }));
    }

    private void Infest(int branches)
    {
        if (Item.ItemList.Find(item => item.Submarine == ship && !item.Removed && item.HasTag(Tags.Ballast) && item.GetComponent<Pump>() != null &&
            item.CurrentHull is { BallastFlora: null }) is not { } pump)
        {
            return;
        }

        Hull room = pump.CurrentHull;
        pump.GetComponent<Pump>().InfectBallast("ballastflora".ToIdentifier(), allowMultiplePerShip: true);
        if (room.BallastFlora is not { } flora)
        {
            return;
        }

        flora.GrowthWarps = branches;
        troubles.Add(new Trouble($"growth from {Name(room)}",
            () => flora.Branches.Exists(branch => branch.IsRoot && branch.Health > 0f) ? Outcome.Open : Outcome.Solved, () =>
            {
                if (room.BallastFlora == flora)
                {
                    flora.Remove();
                }
            }));
    }

    private void CutPower()
    {
        if (Machine<Reactor>() is not { } item || item.GetComponent<Reactor>() is not { } reactor)
        {
            return;
        }

        bool before = reactor.PowerOn;
        Switch(false);
        troubles.Add(new Trouble("reactor off", () => reactor.PowerOn ? Outcome.Solved : Outcome.Open, () => Switch(before || reactor.PowerOn)));

        void Switch(bool on)
        {
            reactor.PowerOn = on;
            reactor.AutoTemp = on;
            if (!on)
            {
                reactor.TargetFissionRate = 0f;
                reactor.TargetTurbineOutput = 0f;
            }

            GameLink.Sync(reactor);
        }
    }

    private void Overheat()
    {
        if (Machine<Reactor>() is not { } item || item.GetComponent<Reactor>() is not { } reactor)
        {
            return;
        }

        reactor.PowerOn = true;
        reactor.Temperature = 100f;
        reactor.FissionRate = reactor.TargetFissionRate = 100f;
        reactor.TurbineOutput = reactor.TargetTurbineOutput = 5f;
        GameLink.Sync(reactor);
        troubles.Add(new Trouble("reactor overheated", () => item.Removed || item.Condition <= 0f ? Outcome.Lost : reactor.Temperature < 65f ? Outcome.Solved : Outcome.Open, () =>
        {
            reactor.Temperature = MathF.Min(reactor.Temperature, 50f);
            reactor.AutoTemp = true;
            GameLink.Sync(reactor);
        }));
    }

    private void Sabotage(int count)
    {
        foreach (Item box in Item.RepairableItems.Where(item => item.Submarine == ship && !item.Removed && item.Prefab.Identifier == "junctionbox" &&
            item.ConditionPercentage > 50f).OrderBy(item => item.ID).Take(count).ToArray())
        {
            Break(box, 0.1f);
        }
    }

    private void Break(Item machine, float left)
    {
        float before = machine.Condition;
        machine.Condition = machine.MaxCondition * left;
        troubles.Add(new Trouble($"{machine.Name} #{machine.ID} broken",
            () => machine.Removed ? Outcome.Lost : AIObjectiveRepairItems.NearlyFullCondition(machine) ? Outcome.Solved : Outcome.Open,
            () => machine.Condition = MathF.Max(machine.Condition, before)));
    }

    private void Injure(int downed)
    {
        var order = crew.OrderBy(bot => bot.IsMedic ? 3 : bot.IsMechanic ? 2 : bot.IsCaptain || bot.IsEngineer ? 1 : 0).ToArray();
        for (int i = 0; i < order.Length; ++i)
        {
            AICharacter bot = order[i];
            var limbs = bot.AnimController.Limbs;
            bool down = i < downed;
            for (int hit = 0; hit < 60 && down && bot.Vitality > Down; ++hit)
            {
                Wound(bot, limbs[hit % limbs.Length], "lacerations", 20f);
            }

            if (!down)
            {
                Wound(bot, bot.AnimController.MainLimb, "lacerations", 20f);
            }

            Wound(bot, bot.AnimController.MainLimb, "bleeding", down ? 15f : 8f);
            if (down)
            {
                troubles.Add(new Trouble($"{bot.Name} knocked out",
                    () => bot.Removed || bot.IsDead ? Outcome.Lost : bot.IsUnconscious ? Outcome.Open : Outcome.Solved, static () => { }));
            }
        }

        troubles.Add(new Trouble("crew bleeding", () => crew.All(bot => bot.Removed || bot.IsDead || bot.Bleeding <= 0f) ? Outcome.Solved : Outcome.Open, () =>
        {
            foreach (AICharacter bot in crew.Where(bot => !bot.Removed && !bot.IsDead))
            {
                bot.CharacterHealth.RemoveNegativeAfflictions();
            }
        }));
    }

    private static void Wound(AICharacter bot, Limb limb, string affliction, float strength) =>
        bot.CharacterHealth.ApplyAffliction(limb, AfflictionPrefab.Prefabs[affliction].Instantiate(strength));

    private Item? Machine<T>() where T : ItemComponent =>
        Item.ItemList.FirstOrDefault(item => item.Submarine == ship && !item.Removed && item.GetComponent<T>() != null);

    private static string Name(Hull room) => string.IsNullOrWhiteSpace(room.DisplayName?.Value) ? $"room #{room.ID}" : room.DisplayName.Value;

    private string Report()
    {
        if (troubles.Count == 0)
        {
            return $"No test scene is running.\n{Help}";
        }

        int settled = troubles.Count(trouble => trouble.Result == Outcome.Solved);
        var lines = new List<string> { $"{scene}, {elapsed:0} s in, {settled} of {troubles.Count} solved" };
        lines.AddRange(troubles.Select(trouble => trouble.Result switch
        {
            Outcome.Solved => $"  solved in {trouble.Seconds:0} s: {trouble.Name}",
            Outcome.Lost => $"  lost after {trouble.Seconds:0} s: {trouble.Name}",
            _ => $"  still going: {trouble.Name}"
        }));

        var alive = crew.Where(bot => !bot.Removed && !bot.IsDead).ToArray();
        int down = alive.Count(bot => bot.IsUnconscious);
        string weakest = alive.MinBy(bot => bot.Vitality) is { } hurt ? $", lowest health {hurt.Vitality:0} ({hurt.Name})" : "";
        lines.Add($"  crew: {alive.Length - down} up, {down} down, {crew.Length - alive.Length} dead{weakest}");

        var wet = Hull.HullList.Where(room => room.Submarine == ship && !room.IsWetRoom && room.WaterPercentage >= 5f)
            .GroupBy(Name).Select(rooms => (Name: rooms.Key, Water: MathF.Min(100f, rooms.Max(room => room.WaterPercentage))))
            .OrderByDescending(room => room.Water).Select(room => $"{room.Name} {room.Water:0}%").ToArray();
        lines.Add($"  flooded rooms: {(wet.Length == 0 ? "none" : string.Join(", ", wet))}");
        return string.Join("\n", lines);
    }

    private string Undo()
    {
        if (troubles.Count == 0)
        {
            return "No test scene is running.";
        }

        foreach (var trouble in troubles)
        {
            trouble.Undo();
        }

        string cleared = $"Cleaned up {scene} after {elapsed:0} s. Water drains on its own, and the dead stay dead.";
        Clear();
        return cleared;
    }
}
