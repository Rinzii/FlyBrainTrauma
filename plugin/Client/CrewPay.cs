using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Barotrauma;
using Barotrauma.Networking;
using HarmonyLib;

namespace FlyBrainTrauma;

internal static class CrewPay
{
    private const int SilentAsks = 3;

    private static readonly HashSet<ushort> flies = new();
    private static GameClient? server;
    private static int unanswered;
    private static bool opened;
    private static string? missing;

    public static void Open(Harmony harmony)
    {
        var show = new HarmonyMethod(typeof(CrewPay), nameof(ShowFlies));
        harmony.Patch(AccessTools.Method(typeof(TabMenu), "CreateWalletCrewFrame"), transpiler: show);
        harmony.Patch(AccessTools.Method(typeof(TabMenu), "SelectElement"), transpiler: show);
        harmony.Patch(AccessTools.Method(typeof(TabMenu), "CreateWalletFrame"),
            transpiler: new HarmonyMethod(typeof(CrewPay), nameof(CountFlies)));
        if (missing != null)
        {
            throw new InvalidOperationException($"The crew pay screen no longer uses {missing}");
        }
    }

    public static bool Asks()
    {
        if (!ReferenceEquals(server, GameMain.Client))
        {
            server = GameMain.Client;
            unanswered = 0;
            flies.Clear();
        }

        bool wasOpen = opened;
        opened = GameSession.IsTabMenuOpen;
        if (!opened || wasOpen || server is null || unanswered >= SilentAsks || GameMain.GameSession?.Campaign is not MultiPlayerCampaign)
        {
            return false;
        }

        ++unanswered;
        return true;
    }

    public static void Receive(PayrollMessage message)
    {
        unanswered = 0;
        if (flies.SetEquals(message.Flies))
        {
            return;
        }

        flies.Clear();
        flies.UnionWith(message.Flies);
        if (GameSession.IsTabMenuOpen && TabMenu.SelectedTab == TabMenu.InfoFrameTab.Crew)
        {
            GameSession.TabMenuInstance.SelectInfoFrameTab(TabMenu.InfoFrameTab.Crew);
        }
    }

    public static void Forget() => flies.Clear();

    internal static bool Walletless(Character character) => character.IsBot && !flies.Contains(character.ID);

    internal static ImmutableHashSet<Character> Payees(CharacterType type)
        => GameSession.GetSessionCrewCharacters(type | CharacterType.Bot).Where(c => !Walletless(c)).ToImmutableHashSet();

    private static IEnumerable<CodeInstruction> ShowFlies(IEnumerable<CodeInstruction> code)
        => Swap(code, AccessTools.PropertyGetter(typeof(Character), nameof(Character.IsBot)), nameof(Walletless));

    private static IEnumerable<CodeInstruction> CountFlies(IEnumerable<CodeInstruction> code)
        => Swap(code, AccessTools.Method(typeof(GameSession), nameof(GameSession.GetSessionCrewCharacters)), nameof(Payees));

    private static List<CodeInstruction> Swap(IEnumerable<CodeInstruction> code, MethodInfo original, string replacement)
    {
        var steps = code.ToList();
        var calls = steps.Where(step => step.Calls(original)).ToList();
        if (calls.Count == 0)
        {
            missing = original.Name;
        }

        foreach (var call in calls)
        {
            call.opcode = OpCodes.Call;
            call.operand = AccessTools.Method(typeof(CrewPay), replacement);
        }

        return steps;
    }
}
