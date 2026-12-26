using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;

namespace FlyBrainTrauma;

internal static class Trade
{
    private const float Toy = 0.6f;
    private const float Gear = 0.9f;
    private static readonly Dictionary<(JobPrefab Job, ItemPrefab Item), bool> known = new();

    public static bool Fits(JobPrefab job, ItemPrefab item)
    {
        if (!known.TryGetValue((job, item), out bool fits))
        {
            known[(job, item)] = fits = !item.IsDangerous && !Poison(item) && (Issued(job, item) || Skilled(job, item));
        }

        return fits;
    }

    public static float Worth(Character bot, ItemPrefab item)
    {
        if (Crave.Wants(bot, item))
        {
            return 1f;
        }

        float fun = Prop.Of(item).Allowed || Comfort.Snack(item) || Paint.Supply(item) ? Toy * (0.8f + 0.4f * Taste(bot, item)) : 0f;
        if (bot.Info?.Job is not { } job || !Fits(job.Prefab, item))
        {
            return fun;
        }

        if (Issued(job.Prefab, item))
        {
            return Gear;
        }

        float level = item.SkillRequirementHints.First(hint => hint.Skill == job.Prefab.PrimarySkill.Identifier).Level;
        return (Toy + (1f - Toy) * level / 100f) * System.Math.Clamp(bot.GetSkillLevel(job.Prefab.PrimarySkill.Identifier) / System.Math.Max(level, 1f), 0f, 1f);
    }

    public static float Need(Character bot, ItemPrefab item)
    {
        int owned = bot.Inventory.FindAllItems(held => held.Prefab == item, recursive: true).Count;
        return 1f - (float)owned / item.GetMaxStackSize(bot.Inventory);
    }

    private static float Taste(Character bot, ItemPrefab item) => (MemoryCue.Of(CrewTask.Pastime, $"{bot.Info?.OriginalName}{item.Identifier}") * 0x9e3779b9u >> 24) / 255f;

    private static bool Issued(JobPrefab job, ItemPrefab item) => job.JobItems.Values.Any(gear =>
        gear.Any(piece => !piece.Outfit && piece.GetItemIdentifier(CharacterTeamType.Team1, false) == item.Identifier)) &&
        !item.ConfigElement.Element.Elements().Any(static part => part.Name.LocalName == nameof(IdCard));

    private static bool Skilled(JobPrefab job, ItemPrefab item) => job.PrimarySkill is { } skill && !item.SkillRequirementHints.IsDefaultOrEmpty &&
        item.SkillRequirementHints.Any(hint => hint.Skill == skill.Identifier) && !Fiery(item) && (!item.Category.HasFlag(MapEntityCategory.Medical) || Heals(item));

    private static bool Fiery(ItemPrefab item) => item.ConfigElement.Element.Descendants().Any(static part =>
        part.Name.LocalName == "Explosion" || part.GetAttributeFloat("fireprobability", 0f) > 0f);

    private static bool Heals(ItemPrefab item) => AfflictionPrefab.Prefabs.Any(harm => !harm.IsBuff && harm.TreatmentSuitabilities.GetValueOrDefault(item.Identifier) > 0f);

    private static bool Poison(ItemPrefab item) => item.ConfigElement.Element.Descendants().Any(static effect =>
        effect.Name.LocalName == "Affliction" && AfflictionPrefab.Prefabs.TryGet(effect.GetAttributeIdentifier("identifier", Identifier.Empty), out var harm) &&
        harm.AfflictionType == AfflictionPrefab.PoisonType);
}
