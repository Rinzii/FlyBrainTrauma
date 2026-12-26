using System;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace FlyBrainTrauma;

internal static partial class BrainPanel
{
    private const float ArrowLength = 90f;

    private static readonly Color Background = new(8, 12, 18, 215);
    private static readonly Color Quiet      = new(150, 160, 170);
    private static readonly Color Bright     = new(235, 240, 245);
    private static readonly Color Amber      = new(255, 176, 64);
    private static readonly Color Threat     = new(255, 96, 84);
    private static readonly Color Go         = new(110, 220, 140);
    private static readonly ConditionalWeakTable<Hull, string> roomNames = new();

    private static string? GoalName(BrainView view, Entity? goal) => goal switch
    {
        Hull room => Destination(room),
        Gap gap => LeakLocation(gap),
        Item item when view.Task is CrewTask.Repair or CrewTask.Check => $"{item.Name}  {item.ConditionPercentage:0}%",
        Character person => person.Name,
        MapEntity equipment => equipment.Name,
        _ => null
    };

    private static string LeakLocation(Gap gap)
    {
        foreach (var linked in gap.linkedTo)
        {
            if (linked is Hull room)
            {
                return Destination(room);
            }
        }

        return $"Breach #{gap.ID}";
    }

    private static string Destination(Hull room)
    {
        if (!string.IsNullOrWhiteSpace(room.RoomName) && !string.Equals(room.DisplayName.Value, "Hull", StringComparison.OrdinalIgnoreCase))
        {
            return room.DisplayName.Value;
        }

        return roomNames.GetValue(room, DescribeRoom);
    }

    private static string DescribeRoom(Hull room)
    {
        if (room.Submarine == null)
        {
            return $"Room #{room.ID}";
        }

        string tag = room.CreateRoomName();
        if (!tag.StartsWith("RoomName.Sub", StringComparison.Ordinal) && TextManager.Get(tag).Value is { Length: > 0 } automatic)
        {
            return automatic;
        }

        float low = room.Position.Y;
        float high = low;
        foreach (var other in Hull.HullList)
        {
            if (other.Submarine == room.Submarine)
            {
                low = Math.Min(low, other.Position.Y);
                high = Math.Max(high, other.Position.Y);
            }
        }

        string? landmark = null;
        float nearest = float.PositiveInfinity;
        foreach (var item in Item.ItemList)
        {
            if (item.CurrentHull != room || item.ParentInventory != null || item.GetComponent<Repairable>() == null)
            {
                continue;
            }

            float distance = Vector2.DistanceSquared(room.Position, item.Position);
            if (distance < nearest)
            {
                nearest = distance;
                landmark = item.Name;
            }
        }

        return BrainView.RoomName(landmark, room.Position.Y, low, high, room.ID);
    }

    private static void DrawArrow(SpriteBatch batch, Vector2 body, float walk)
    {
        if (walk == 0f)
        {
            return;
        }

        float scale = GUI.Scale;
        Vector2 tip = body + new Vector2(walk * ArrowLength * scale, 0f);
        float back  = -MathF.Sign(walk) * 14f * scale;
        GUI.DrawLine(batch, body, tip, Go, 0f, 4f);
        GUI.DrawLine(batch, tip, tip + new Vector2(back, 10f * scale), Go, 0f, 4f);
        GUI.DrawLine(batch, tip, tip + new Vector2(back, -10f * scale), Go, 0f, 4f);
    }

    private static string Fit(string name, float width) => ToolBox.LimitString(name, GUIStyle.SmallFont, (int)width).Value;

    private static void Write(SpriteBatch batch, Vector2 position, string text, Color color)
        => GUI.DrawString(batch, position, text, color, null, 0, GUIStyle.SmallFont);
}
