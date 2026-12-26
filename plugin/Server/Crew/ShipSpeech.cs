using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace FlyBrainTrauma;

internal sealed partial class CrewBrain
{
    private readonly HashSet<Moment> shipEvents = new();
    private (int Balance, int Share)? lastPay;
    private bool? nearOutpost;
    private MovementOrders movementOrders;

    private void ClearShip()
    {
        shipEvents.Clear();
        lastPay = null;
        nearOutpost = null;
        movementOrders = default;
    }

    private void ObserveShip()
    {
        if (bot!.IsCaptain)
        {
            ObserveBridge(bot, fly!.Scene);
        }
        else if (bot.IsAssistant)
        {
            ObserveAssignment(bot, fly!.Scene);
        }
    }

    private void ShipEvent(Moment moment, bool active, Character? recipient = null)
    {
        if (!active)
        {
            shipEvents.Remove(moment);
        }
        else if (shipEvents.Add(moment))
        {
            React(moment, recipient == null ? default : NearAndVisible, recipient);
        }
    }

    private void ObserveBridge(AICharacter captain, CrewScene scene)
    {
        var helm = captain.SelectedItem?.GetComponent<Steering>();
        if (helm == null && fly!.Acting && work.Goal?.Target is Item station)
        {
            helm = station.GetComponent<Steering>();
        }

        ShipEvent(Moment.TakeCommand, helm != null && work.Goal?.Task == CrewTask.Operate);
        ShipEvent(Moment.NavigationLost, helm is { AutoPilot: true, SteeringPath.Unreachable: true } || fly!.OffCourse ||
            helm?.Item.Condition <= 0f || fly!.Navigating && fly.IsCurrentPathUnreachable);

        var engineer = helm is { HasPower: false } ? NearbyCrewmate("engineer") : null;
        ShipEvent(Moment.PowerLoss, engineer != null, engineer);

        if (captain.Submarine is { Info.IsOutpost: false } sub && Level.Loaded is { } level)
        {
            bool approaching = level.EndOutpost != null && sub.AtEndExit || level.StartOutpost != null && sub.AtStartExit;
            if (approaching && nearOutpost == false)
            {
                React(Moment.ApproachOutpost);
            }

            nearOutpost = approaching;
        }

        ShipEvent(Moment.Evacuation, work.Goal?.Task == CrewTask.Safety && captain.CurrentHull is { } room &&
            (room.LethalPressure > 0f || room.WaterPercentage > 55f || CrewSenses.VisibleFire(captain, room) > 0f));

        bool negotiating = false;
        bool disobeying = false;
        foreach (var peer in scene.People)
        {
            if (!CrewScene.Aware(peer))
            {
                continue;
            }

            if (peer.CampaignInteractionType is CampaignMode.InteractionType.Store or CampaignMode.InteractionType.Crew or
                CampaignMode.InteractionType.PurchaseSub or CampaignMode.InteractionType.Upgrade &&
                Vector2.DistanceSquared(captain.WorldPosition, peer.WorldPosition) <= 250f * 250f)
            {
                negotiating = true;
            }

            if (peer.TeamID == captain.TeamID && peer.CurrentOrders is { Count: > 0 } orders &&
                orders[0].Identifier == "wait" && orders[0].TargetPosition is { } post && peer.CurrentHull == post.Hull)
            {
                var offset = peer.WorldPosition - post.WorldPosition;
                disobeying |= offset.LengthSquared() > 150f * 150f && Vector2.Dot(offset, peer.AnimController.TargetMovement) > 0f;
            }
        }

        ShipEvent(Moment.Negotiating, negotiating);
        ShipEvent(Moment.Disobedience, disobeying);
    }

    private void ObserveAssignment(AICharacter assistant, CrewScene scene)
    {
        bool wait = false;
        bool leave = false;
        bool cleanup = false;
        bool cargo = false;
        foreach (var order in scene.Orders)
        {
            wait |= order.Identifier == "wait";
            leave |= order.Identifier == "follow" || order.Identifier == "return";
            cleanup |= order.Identifier == "cleanupitems";
            cargo |= order.Identifier == "loaditems";
        }

        ShipEvent(Moment.ConflictingOrders, movementOrders.Conflict(wait, leave, engine.UpdateIndex));
        ShipEvent(Moment.Cleaning, cleanup);

        var wallet = assistant.Wallet;
        if (lastPay is { } previous && (wallet.Balance > previous.Balance || wallet.RewardDistribution != previous.Share))
        {
            React(Moment.Pay);
        }

        lastPay = (wallet.Balance, wallet.RewardDistribution);

        bool food = false;
        if (assistant.Inventory is { } inventory)
        {
            for (int i = 0; i < inventory.Capacity; ++i)
            {
                if (inventory.GetItemAt(i) is not { } item)
                {
                    continue;
                }

                food |= item.HasTag("fooditem".ToIdentifier()) || item.HasTag("vanillafooditem".ToIdentifier());
                cargo |= item.HasTag("crate".ToIdentifier());
            }
        }

        ShipEvent(Moment.Food, food);
        ShipEvent(Moment.Cargo, cargo);

        if (scene.Orders.Count > 0 && shipEvents.Add(Moment.Employment))
        {
            React(Moment.Employment);
        }
    }
}
