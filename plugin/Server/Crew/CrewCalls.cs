using Barotrauma;
using Barotrauma.Networking;

namespace FlyBrainTrauma;

internal static class CrewCalls
{
    public static void Raise(AICharacter bot, CrewGoal goal)
    {
        string? problem = goal switch
        {
            { Task: CrewTask.Fire } => "reportfire",
            { Task: CrewTask.Prune } => "reportballastflora",
            { HullBreach: true } => "reportbreach",
            { Task: CrewTask.Combat } => "reportintruders",
            { Task: CrewTask.Rescue, Target: Character patient } when !bot.IsMedic && (patient != bot || CrewSenses.Frail(bot)) => "requestfirstaid",
            _ => null
        };

        Hull? room = goal.Target switch
        {
            Hull burning => burning,
            Gap breach => breach.FlowTargetHull,
            Character person => person.CurrentHull,
            _ => null
        };

        if (problem == null || room == null || !bot.IsOnPlayerTeam || !bot.CanSpeak || bot.SpeechImpediment >= 100f ||
            GameMain.GameSession?.CrewManager is not { } crew)
        {
            return;
        }

        if (goal.Target == bot && crew.ActiveOrders.Exists(call => call.Order is { } made && made.OrderGiver == bot && made.Identifier == problem))
        {
            return;
        }

        var report = new Order(OrderPrefab.Prefabs[problem], room, targetItem: null, orderGiver: bot);
        if (!crew.AddOrder(report, report.FadeOutTime))
        {
            return;
        }

        string text = report.GetChatMessage("", room.DisplayName?.Value ?? "", givingOrderToSelf: false);
        bot.Speak(text, ChatMessageType.Order);
        GameLink.Report(bot, report, text);
        HumanAIController.ReportProblem(bot, report, room);
    }
}
