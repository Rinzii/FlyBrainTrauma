using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace FlyBrainTrauma;

internal static class Shore
{
    private const float Alarm = 0.9f;
    private const float OpenHole = 0.1f;

    public static Submarine? Port()
    {
        if (!Level.IsLoadedFriendlyOutpost || Submarine.MainSub is not { } ship || Level.Loaded.StartOutpost is not { } outpost)
        {
            return null;
        }

        return ship.DockedTo.Contains(outpost) ? outpost : null;
    }

    public static Hull? Trouble(Submarine ship) =>
        Hull.HullList.Find(room => room.Submarine == ship && (room.FireSources.Count > 0 || CrewSenses.Flooded(room))) ??
        Gap.GapList.Find(gap => gap.Submarine == ship && !gap.IsRoomToRoom && gap.ConnectedDoor == null && gap.Open > OpenHole)?.FlowTargetHull ??
        Character.CharacterList.Find(other => other.Submarine == ship && other is { IsDead: false, Enabled: true, IsPet: false } &&
            other.TeamID != ship.TeamID && other.TeamID != CharacterTeamType.FriendlyNPC)?.CurrentHull;

    public static void Offer(AICharacter bot, FlyCrewController crew, List<CrewGoal> goals, ulong update)
    {
        if (!crew.Crew || crew.Scene.Port is not { } port || Submarine.MainSub is not { } ship)
        {
            return;
        }

        bool ashore = crew.Ashore;
        if (ashore && (crew.Scene.Trouble ?? Called(ship)) is { } post)
        {
            goals.RemoveAll(static goal => goal.Spare);
            goals.Add(new(CrewTask.Respond, post, Alarm));
            return;
        }

        if (!ashore && (!crew.Scene.Leisure || crew.Scene.Trouble != null) || Nearest(bot, ashore ? ship : port) is not { } room)
        {
            return;
        }

        if (ashore && crew.Scene.Orders.Find(CrewSenses.IsShipOrder) is { } order)
        {
            goals.Add(new(CrewTask.Respond, room, Alarm, order));
            return;
        }

        float interest = crew.Scene.LastCrossing is { } last ? System.Math.Min(0.6f, 0.1f + (update - last) / 28800f) : 0.7f;
        goals.Add(new(CrewTask.Inspect, room, interest));
    }

    public static bool Fits(CrewGoal goal) => goal.Order != null || goal.Task is CrewTask.Safety or CrewTask.Retreat or CrewTask.Oxygen or CrewTask.DivingGear or
        CrewTask.Combat or CrewTask.Rescue or CrewTask.Respond or CrewTask.Pastime or CrewTask.Inspect or CrewTask.Socialize;

    private static Hull? Called(Submarine ship) => GameMain.GameSession?.CrewManager?.ActiveOrders
        .Select(static call => call.Order is { IsReport: true, TargetEntity: Hull room } ? room : null).FirstOrDefault(room => room?.Submarine == ship);

    private static Hull? Nearest(Character bot, Submarine place) => Hull.HullList
        .Where(room => room.Submarine == place && !room.IsWetRoom && room.RectWidth >= 200 && room.CeilingHeight >= 170f)
        .MinBy(room => Vector2.DistanceSquared(room.WorldPosition, bot.WorldPosition));
}
