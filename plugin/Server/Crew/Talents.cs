using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Barotrauma;

namespace FlyBrainTrauma;

internal static class Talents
{
    private static readonly Type treeType = typeof(TalentPrefab).Assembly.GetType("Barotrauma.TalentTree", throwOnError: true)!;
    private static readonly IEnumerable<Prefab> trees = (IEnumerable<Prefab>)treeType.GetField("JobTalentTrees")!.GetValue(null)!;
    private static readonly FieldInfo everyTalent = treeType.GetField("AllTalentIdentifiers")!;
    private static readonly Func<Character, Identifier, IReadOnlyCollection<Identifier>, bool> viable = treeType
        .GetMethod("IsViableTalentForCharacter", [typeof(Character), typeof(Identifier), typeof(IReadOnlyCollection<Identifier>)])!
        .CreateDelegate<Func<Character, Identifier, IReadOnlyCollection<Identifier>, bool>>();
    private static readonly ConditionalWeakTable<TalentPrefab, string> cues = new();
    private static readonly ConditionalWeakTable<TalentPrefab, StrongBox<CrewTask?>> subjects = new();
    private static readonly string[] features = ["stattype", "skillidentifier", "tags", "abilityeffecttype", "weapontype", "upgradecategory", "resistanceid"];
    private static readonly (string Word, CrewTask Task)[] topics =
    [
        ("structure", CrewTask.Leak), ("leak", CrewTask.Leak), ("repair", CrewTask.Repair), ("mechanical", CrewTask.Repair), ("electrical", CrewTask.Repair),
        ("medical", CrewTask.Rescue), ("treatment", CrewTask.Rescue), ("cpr", CrewTask.Rescue), ("turret", CrewTask.Defend), ("weapon", CrewTask.Combat),
        ("ranged", CrewTask.Combat), ("melee", CrewTask.Combat), ("helm", CrewTask.Operate), ("engine", CrewTask.Operate), ("reactor", CrewTask.Operate),
        ("pump", CrewTask.Drain)
    ];

    public static void Offer(AICharacter bot, FlyCrewController crew, List<CrewGoal> goals)
    {
        if (bot.Info is not { } info || info.GetAvailableTalentPoints() <= 0 || info.Job?.Prefab is not { } job ||
            trees.FirstOrDefault(tree => tree.Identifier == job.Identifier) is not { } tree)
        {
            return;
        }

        var owned = Owned(info);
        foreach (Identifier id in (IEnumerable<Identifier>)everyTalent.GetValue(tree)!)
        {
            if (TalentPrefab.TalentPrefabs.TryGet(id, out TalentPrefab? talent) && Legal(bot, talent!, owned))
            {
                goals.Add(CrewGoal.Pastime(Deed.Learn, bot, talent));
            }
        }
    }

    public static bool Possible(AICharacter bot, FlyCrewController crew, CrewGoal goal) =>
        goal.Target == bot && goal.Thing is TalentPrefab talent && Legal(bot, talent);

    public static Leisure? Start(Character bot, AIObjectiveManager manager, FlyCrewController crew, CrewGoal goal) =>
        goal.Target == bot && goal.Thing is TalentPrefab talent ? new Lesson(bot, manager, talent) : null;

    public static string Cue(CrewGoal goal) => goal.Thing is TalentPrefab talent ? cues.GetValue(talent, Traits) : "";

    public static string Name(CrewGoal goal) => goal.Thing is TalentPrefab talent ? talent.DisplayName.Value : "";

    public static CrewTask? Topic(TalentPrefab talent) => subjects.GetValue(talent, static talent => new StrongBox<CrewTask?>(Subject(talent))).Value;

    private static CrewTask? Subject(TalentPrefab talent)
    {
        var votes = new Dictionary<CrewTask, int>();
        foreach (string part in Parts(talent))
        {
            foreach (var (word, task) in topics)
            {
                if (part.Contains(word, StringComparison.Ordinal))
                {
                    votes[task] = votes.GetValueOrDefault(task) + 1;
                    break;
                }
            }
        }

        var ranked = votes.OrderByDescending(static vote => vote.Value).ToList();

        return ranked.Count > 0 && (ranked.Count == 1 || ranked[0].Value > ranked[1].Value) ? ranked[0].Key : null;
    }

    public static bool Legal(Character bot, TalentPrefab talent) => bot.Info is { } info && Legal(bot, talent, Owned(info));

    private static bool Legal(Character bot, TalentPrefab talent, IReadOnlyCollection<Identifier> owned) =>
        bot.Info is { } info && !info.UnlockedTalents.Contains(talent.Identifier) && info.GetAvailableTalentPoints() > 0 &&
        viable(bot, talent.Identifier, owned);

    private static List<Identifier> Owned(CharacterInfo info) => info.GetUnlockedTalentsInTree().ToList();

    private static string Traits(TalentPrefab talent) => string.Join(' ', Parts(talent).Distinct().OrderBy(static part => part, StringComparer.Ordinal));

    private static IEnumerable<string> Parts(TalentPrefab talent)
    {
        foreach (var part in talent.ConfigElement.Element.Descendants())
        {
            string kind = part.Name.LocalName;
            if (kind.StartsWith("CharacterAbility", StringComparison.OrdinalIgnoreCase) || kind.StartsWith("AbilityCondition", StringComparison.OrdinalIgnoreCase))
            {
                yield return kind.ToLowerInvariant();
            }

            foreach (var attribute in part.Attributes())
            {
                if (!features.Contains(attribute.Name.LocalName.ToLowerInvariant()))
                {
                    continue;
                }

                foreach (string token in attribute.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    yield return token.ToLowerInvariant();
                }
            }
        }
    }
}

internal sealed class Lesson(Character bot, AIObjectiveManager manager, TalentPrefab talent) : Leisure(bot, manager)
{
    private const float Vivid = 1f;

    public override Savor Savor => done ? new Savor(Vivid: Vivid) : default;

    protected override void Act(float deltaTime)
    {
        if (done)
        {
            return;
        }

        done = Talents.Legal(character, talent) && character.GiveTalent(talent);
        Abandon = !done;
        if (done)
        {
            Pastimes.Say(character, $"Picked a talent: {talent.DisplayName.Value}.", "flybraintalent");
        }
    }
}
