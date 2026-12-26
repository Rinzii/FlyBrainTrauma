using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;

namespace FlyBrainTrauma;

internal static class GameLink
{
#if FBT_SOLO
    public static bool Played(AICharacter bot) => bot == Character.Controlled;

    public static bool Disconnected(AICharacter bot) => false;

    public static bool Saves(CharacterInfo info) => true;

    public static void Sync(Steering helm)
    {
    }

    public static void Sync(Reactor reactor)
    {
    }

    public static void Announce(HumanAIController human)
    {
    }

    public static void Report(AICharacter bot, Order report, string text)
    {
    }
#else
    public static bool Played(AICharacter bot)
    {
        if (GameMain.Server is not { } server)
        {
            return false;
        }

        foreach (var client in server.ConnectedClients)
        {
            if (client.CharacterInfo == bot.Info || client.Character == bot)
            {
                return true;
            }
        }

        return false;
    }

    public static bool Disconnected(AICharacter bot) => bot.ClientDisconnected;

    public static bool Saves(CharacterInfo info) => Level.Loaded == null || info.IsNewHire || info.IsOnReserveBench ||
        (info.Character != null || info.PendingSpawnToActiveService) && info.Character is not { IsDead: true };

    public static void Sync(Steering helm) => helm.UnsentChanges = true;

    public static void Sync(Reactor reactor) => reactor.Item.CreateServerEvent(reactor);

    public static void Announce(HumanAIController human)
    {
        if (GameMain.Server?.EntityEventManager is { } events)
        {
            var type = human.ObjectiveManager.GetCurrentOrderInfo() == null
                ? AIObjectiveManager.ObjectiveType.Objective : AIObjectiveManager.ObjectiveType.Order;
            events.CreateEvent(human.Character, new Character.ObjectiveManagerStateEventData(type));
        }
    }

    public static void Report(AICharacter bot, Order report, string text) =>
        GameMain.Server?.SendOrderChatMessage(new OrderChatMessage(report.WithManualPriority(CharacterInfo.HighestManualOrderPriority), text, null, bot));
#endif
}
