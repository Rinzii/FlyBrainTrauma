using System;
using Barotrauma;

namespace FlyBrainTrauma;

internal static class WorldBot
{
    public static bool Available(AICharacter bot)
    {
        if (bot.Removed || bot.IsDead || !bot.Enabled || !bot.IsHuman || !bot.IsBot || bot.ClientDisconnected ||
            bot.Info is not { IsOnReserveBench: false, PermanentlyDead: false } || bot.IsIncapacitated ||
            bot.TeamID is not (CharacterTeamType.Team1 or CharacterTeamType.FriendlyNPC) ||
            bot.TeamID != bot.OriginalTeamID || HasPlayer(bot) ||
            bot.AIController is not HumanAIController controller ||
            (controller.GetType() != typeof(HumanAIController) && controller is not FlyCrewController))
        {
            return false;
        }

        if (bot.DisabledByEvent || bot.HasTeamChange("original") || bot.WasSpawnedByMission ||
            bot.IsEscorted || bot.IsHostileEscortee || bot.IsHandcuffed ||
            bot.TeamID == CharacterTeamType.FriendlyNPC && (bot.IsSecurity || bot.IsWatchman || bot.IsCaptain) ||
            bot.IsVip || bot.IsPrisoner ||
            bot.HasJob("vip") || bot.HasJob("outpostmanager") || controller.ShipCommandManager?.Commander == bot ||
            bot.CampaignInteractionType != CampaignMode.InteractionType.None || !bot.MerchantIdentifier.IsEmpty ||
            bot.ActiveConversation != null || bot.CustomInteractHUDText != null || ProtectedRole(bot.HumanPrefab))
        {
            return false;
        }

        if (bot.IsTraitor || bot.IsCriminal || bot.IsActingOffensively || bot.ForceOffensiveCombatBehavior ||
            bot.CombatAction != null || controller.Ceasefire || controller.IsInHostileFaction() ||
            bot.IsHostileToPlayerTeam || bot.IsCurrentlyAttackingPlayer)
        {
            return false;
        }

        var manager = controller.ObjectiveManager;
        if (bot.CurrentOrders is { Count: > 0 } || manager.CurrentOrder != null || manager.CurrentOrders.Count != 0 ||
            manager.CurrentObjective is { } current && ProtectedObjective(current))
        {
            return false;
        }

        foreach (var objective in manager.Objectives)
        {
            if (ProtectedObjective(objective)) { return false; }
        }

        foreach (var objective in manager.DelayedObjectives.Keys)
        {
            if (ProtectedObjective(objective)) { return false; }
        }

        if (GameMain.GameSession?.EventManager is { } events)
        {
            foreach (var active in events.ActiveEvents)
            {
                if (active is not ScriptedEvent script) { continue; }

                foreach (var targets in script.Targets.Values)
                {
                    if (targets.Contains(bot)) { return false; }
                }
            }
        }

        return true;
    }

    private static bool HasPlayer(AICharacter bot)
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

    private static bool ProtectedRole(HumanPrefab? prefab)
    {
        if (prefab == null) { return false; }

        if (prefab.CampaignInteractionType != CampaignMode.InteractionType.None || prefab.StoreIdentifiers.Count != 0 ||
            prefab.Behavior is AIObjectiveIdle.BehaviorType.StayInHull or AIObjectiveIdle.BehaviorType.Patrol ||
            prefab.Identifier.Value.EndsWith("missiongiver", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var tag in prefab.GetTags())
        {
            if (tag == "securitynpc" || tag == "hostage" || tag == "prisoner" || tag == "outpostmanager") { return true; }
        }

        return false;
    }

    private static bool ProtectedObjective(AIObjective objective)
    {
        if (objective.SourceEventAction != null || objective.SourceObjective?.SourceEventAction != null ||
            objective is AIObjectiveCombat or AIObjectiveIdle
            { Behavior: AIObjectiveIdle.BehaviorType.StayInHull or AIObjectiveIdle.BehaviorType.Patrol })
        {
            return true;
        }

        if (objective.CurrentSubObjective == null) { return false; }

        foreach (var child in objective.SubObjectives)
        {
            if (ProtectedObjective(child)) { return true; }
        }

        return false;
    }
}
