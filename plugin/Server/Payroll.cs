using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using HarmonyLib;

namespace FlyBrainTrauma;

internal static class Payroll
{
    private static bool open;

    public static PayrollMessage List => new() { Flies = open ? FlyWallets.Flies.Select(static fly => fly.ID).ToArray() : [] };

    public static void Open(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(Mission), nameof(Mission.DistributeRewardsToCrew)),
            prefix: new HarmonyMethod(typeof(Payroll), nameof(Include)));
        harmony.Patch(AccessTools.Method(typeof(MultiPlayerCampaign), "UpdateClientsToCheck"),
            postfix: new HarmonyMethod(typeof(Payroll), nameof(Sync)));
        open = true;
    }

    private static void Include(ref IEnumerable<Character> crew) => crew = crew.Concat(FlyWallets.Flies).ToArray();

    private static void Sync(Dictionary<ushort, Wallet> ___walletsToCheck, float ___clientCheckTimer)
    {
        // The game clears the wallet list when it resets this timer.
        if (___clientCheckTimer != 0f)
        {
            return;
        }

        foreach (var fly in FlyWallets.Flies)
        {
            ___walletsToCheck[fly.ID] = fly.Wallet;
        }
    }
}
