using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using HarmonyLib;

namespace FlyBrainTrauma;

internal static class TalentGuard
{
    public static void Open(Harmony harmony) =>
        harmony.Patch(AccessTools.Method(typeof(TalentPrefab).Assembly.GetType("Barotrauma.TalentTree", throwOnError: true), "IsViableTalentForCharacter",
            [typeof(Character), typeof(Identifier), typeof(IReadOnlyCollection<Identifier>)]), postfix: new HarmonyMethod(typeof(TalentGuard), nameof(Spare)));

    private static void Spare(Character character, Identifier talentIdentifier, IReadOnlyCollection<Identifier> selectedTalents, ref bool __result)
    {
        if (!__result || character.Info is not { } info || info.UnlockedTalents.Contains(talentIdentifier))
        {
            return;
        }

        __result = info.GetAvailableTalentPoints() > selectedTalents.Count(talent => !info.UnlockedTalents.Contains(talent));
    }
}
