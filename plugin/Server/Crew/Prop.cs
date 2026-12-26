using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Items.Components;

namespace FlyBrainTrauma;

internal sealed class Prop
{
    private const float LoudestRange = 1000f;
    private static readonly ConditionalWeakTable<ItemPrefab, Prop> known = new();
    private static readonly string[] harmlessParts = ["holdable", "wearable", "rangedweapon", "lightcomponent"];
    private static readonly string[] harmlessEffects = ["sound", "conditional", "particleemitter", "animation"];
    private static readonly string[] harmlessChanges =
    [
        "type", "target", "targetitemcomponent", "targetlimb", "targetlimbs", "disabledeltatime", "setvalue", "comparison", "stackable", "interval",
        "delay", "duration", "range", "tags", "statuseffecttags", "hideface", "checkconditionalalways", "conditionalcomparison", "forceplaysounds"
    ];

    private Prop(ItemPrefab prefab)
    {
        var config = prefab.ConfigElement.Element;
        Loudness = config.Descendants().Where(static part => Is(part, "sound"))
            .Select(static sound => sound.GetAttributeFloat("range", 0f)).DefaultIfEmpty(0f).Max() / LoudestRange;
        if (Dangerous(prefab, config))
        {
            return;
        }

        Playable = config.Elements().Any(static part => (Is(part, "holdable") || Is(part, "rangedweapon")) && Sounds(part));
        Wearable = config.Elements().Any(static part => Is(part, "wearable") && Hat(part));
    }

    public bool Playable { get; }
    public bool Wearable { get; }
    public float Loudness { get; }
    public bool Allowed => Playable || Wearable;

    public static Prop Of(ItemPrefab prefab) => known.GetValue(prefab, static prefab => new Prop(prefab));

    public static bool Fair(Character bot, Item item) => !item.Removed && !item.Illegitimate && item.IsInteractable(bot) && !item.IgnoreByAI(bot) &&
        item.GetRootInventoryOwner() switch
        {
            Character owner => owner == bot,
            Item cabinet => cabinet == item || cabinet.Submarine is { Info.IsPlayer: true } && cabinet.IsInteractable(bot) && Storage(cabinet),
            _ => true
        };

    public static Item Place(Item item) => item.GetRootInventoryOwner() as Item ?? item;

    public static bool Held(Character bot, Item item) => item.GetRootInventoryOwner() == bot;

    public static bool Big(Item item) => !item.AllowedSlots.Contains(InvSlotType.Any);

    public static void FreeHands(Character bot, Item? keep, bool keepBig)
    {
        foreach (Item item in bot.HeldItems.ToArray())
        {
            if (item == keep || !Of(item.Prefab).Allowed || keepBig && Big(item))
            {
                continue;
            }

            bot.Unequip(item);
        }
    }

    private static bool Storage(Item cabinet) => cabinet.GetComponent<ItemContainer>() != null && cabinet.GetComponent<Fabricator>() == null &&
        cabinet.GetComponent<Deconstructor>() == null;

    private static bool Is(XElement part, string name) => part.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase);

    private static bool Dangerous(ItemPrefab prefab, XElement config) =>
        prefab.Tags.Any(static tag => tag == "weapon" || tag == "provocativetohumanai" || tag == Tags.DivingGear || tag == "skillbook" || tag == "traitormissionitem") ||
        config.Elements().Any(static part => Is(part, "aitarget") && (part.GetAttributeFloat("soundrange", 0f) > 0f ||
            part.GetAttributeFloat("maxsoundrange", 0f) > 0f || part.GetAttributeFloat("minsoundrange", 0f) > 0f)) ||
        config.Elements().Any(static part => Component(part) && !harmlessParts.Contains(part.Name.LocalName.ToLowerInvariant())) ||
        config.Elements().Any(static part => Is(part, "rangedweapon") && part.Elements().Any(static need => Is(need, "requireditem") || Is(need, "requireditems"))) ||
        config.Descendants().Any(static part => Is(part, "statuseffect") && Harmful(part));

    private static bool Component(XElement part) => typeof(ItemComponent).Assembly
        .GetType($"Barotrauma.Items.Components.{part.Name.LocalName}", throwOnError: false, ignoreCase: true)?.IsSubclassOf(typeof(ItemComponent)) == true;

    private static bool Harmful(XElement effect) =>
        effect.Attributes().Any(static change => !harmlessChanges.Contains(change.Name.LocalName.ToLowerInvariant())) ||
        effect.Elements().Any(static part => !harmlessEffects.Contains(part.Name.LocalName.ToLowerInvariant()));

    private static bool Sounds(XElement part) => part.Elements().Any(static effect =>
        "OnUse".Equals(effect.GetAttributeString("type", ""), StringComparison.OrdinalIgnoreCase) &&
        (Is(effect, "sound") || effect.Elements().Any(static child => Is(child, "sound"))));

    private static bool Hat(XElement part) => part.GetAttributeFloat("armorvalue", 0f) <= 0f &&
        part.GetAttributeString("slots", "").Split(',', '+').Select(static slot => slot.Trim())
            .All(static slot => slot.Equals("Any", StringComparison.OrdinalIgnoreCase) || slot.Equals("Head", StringComparison.OrdinalIgnoreCase));
}
