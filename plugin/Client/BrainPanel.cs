using System;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace FlyBrainTrauma;

internal static partial class BrainPanel
{
    private const float TopRateHz    = 200f;
    private const float PanelWidth   = 376f;
    private const float LabelWidth   = 72f;
    private const float Padding      = 8f;
    private const float GraphHeight  = 28f;
    private const float AboveHead    = 110f;
    private const float ArrowLength  = 90f;
    private const float ApproachMps  = 0.4f;

    private static readonly Color Background = new(8, 12, 18, 215);
    private static readonly Color Quiet      = new(150, 160, 170);
    private static readonly Color Bright     = new(235, 240, 245);
    private static readonly Color Amber      = new(255, 176, 64);
    private static readonly Color Threat     = new(255, 96, 84);
    private static readonly Color Go         = new(110, 220, 140);
    private static readonly ConditionalWeakTable<Hull, string> roomNames = new();

    public static void Draw(SpriteBatch batch, BrainView view, bool compact)
    {
        if (!view.HasBot || Entity.FindEntityByID(view.Bot) is not Character bot || Screen.Selected?.Cam is not { } camera)
        {
            GUI.DrawString(batch, new Vector2(20f, GameMain.GraphicsHeight * 0.2f), view.Standby(), Quiet, Background, 6, GUIStyle.SmallFont);

            return;
        }

        Vector2 body = camera.WorldToScreen(bot.DrawPosition);
        var target   = Entity.FindEntityByID(view.Target) as Character;
        if (target is not null)
        {
            bool approaches = view[Readout.ClosingMps] >= ApproachMps;
            GUI.DrawLine(batch, body, camera.WorldToScreen(target.DrawPosition), approaches ? Threat : Quiet, 0f, approaches ? 3f : 1f);
        }

        Entity? goal = Entity.FindEntityByID(view.Goal);
        if (goal is not null && goal != target && goal != bot)
        {
            GUI.DrawLine(batch, body, camera.WorldToScreen(goal.DrawPosition), Go, 0f, 1f);
        }

        string? goalName = GoalName(view, goal);

        DrawArrow(batch, body, view[Readout.Walk]);
        string distance = goal == null || goal == bot ? "" : $"  {Vector2.Distance(bot.WorldPosition, goal.WorldPosition) * Physics.DisplayToRealWorldRatio:0.0} m";
        if (compact)
        {
            string title = $"{bot.Name}   {view.TaskName()}   {view[Readout.Speed]:0.00}x";
            string action = Fit(view.GoalName(goalName) + distance, PanelWidth * GUI.Scale);
            var label = body - new Vector2(0f, AboveHead * GUI.Scale);
            GUI.DrawString(batch, label, $"{title}\n{action}", Bright, Background, 6, GUIStyle.SmallFont);
            return;
        }

        DrawPanel(batch, body, view, bot.Name, bot.Info?.Job?.Name.Value, target?.Name, goalName, distance);
    }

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

    private static void DrawPanel(SpriteBatch batch, Vector2 body, BrainView view, string name, string? role, string? target, string? goal, string distance)
    {
        float scale   = GUI.Scale;
        float row     = GUIStyle.SmallFont.MeasureString("Ag").Y + 2f * scale;
        float padding = Padding * scale;
        int rows = 7 + (view.HasCrew ? 2 : 0) + (view.HasDetails ? 1 : 0) + (view.HasMetrics ? 5 : 0) + (view.HasRegions ? 2 : 0);
        var size = new Vector2(PanelWidth * scale, row * rows + GraphHeight * scale + padding * (view.HasMetrics ? 5f : 3f));
        var corner    = new Vector2(body.X - size.X / 2f, body.Y - AboveHead * scale - size.Y);
        corner.X      = Math.Clamp(corner.X, 0f, Math.Max(0f, GameMain.GraphicsWidth - size.X));
        corner.Y      = Math.Clamp(corner.Y, 0f, Math.Max(0f, GameMain.GraphicsHeight - size.Y));
        GUI.DrawRectangle(batch, corner, size, Background, isFilled: true);

        bool muted  = view[Readout.Muted] != 0f;
        Vector2 pen = corner + new Vector2(padding);
        string job = Fit(role ?? "Crew", size.X * 0.45f);
        float jobStart = size.X - 2f * padding - GUIStyle.SmallFont.MeasureString(job).X;
        Write(batch, pen, Fit(name, jobStart - padding), Bright);
        Write(batch, pen + new Vector2(jobStart, 0f), job, muted ? Threat : Go);

        pen.Y += row;
        float room = size.X - padding * 2f - LabelWidth * scale;
        if (view.HasDetails)
        {
            Row(batch, pen, "task", view.TaskName());
            pen.Y += row;
        }

        if (view.HasCrew)
        {
            Row(batch, pen, "goal", Fit(view.GoalName(goal), room - GUIStyle.SmallFont.MeasureString(distance).X) + distance);
            pen.Y += row;
        }

        Row(batch, pen, "state", view.Decides());
        pen.Y += row;
        float suffix = GUIStyle.SmallFont.MeasureString(view.Sees("")).X;
        Row(batch, pen, "sees", view.Sees(Fit(target ?? "someone", room - suffix)));
        pen.Y += row;
        Eyes(batch, pen, "LC4", view[Readout.Lc4LeftHz], view[Readout.Lc4RightHz], size.X, row);
        pen.Y += row;
        Eyes(batch, pen, "LPLC2", view[Readout.Lplc2LeftHz], view[Readout.Lplc2RightHz], size.X, row);
        pen.Y += row;
        Row(batch, pen, "escape", $"{view[Readout.GiantFiberHz]:0} Hz giant fiber");
        pen.Y += row;
        Graph(batch, pen, new Vector2(size.X - padding * 2f, GraphHeight * scale), view);
        pen.Y += GraphHeight * scale + padding;

        if (view.HasCrew)
        {
            Row(batch, pen, "drive", view.Drives());
            pen.Y += row;
        }

        if (view.HasMetrics)
        {
            pen.Y += padding;
            Row(batch, pen, "learning", view.Learning());
            pen.Y += row;
            Row(batch, pen, "sums", view.Weights());
            pen.Y += row + padding;
        }

        Row(batch, pen, "brain", view.Pace());
        if (view.HasMetrics)
        {
            pen.Y += row;
            Row(batch, pen, "delay", view.Delay());
            pen.Y += row;
            Row(batch, pen, "backend", view.Backend());
            pen.Y += row;
            Row(batch, pen, "GPU", view.GpuTime());
        }

        if (view.HasRegions)
        {
            pen.Y += row;
            Row(batch, pen, "regional", view.Regions());
            pen.Y += row;
            Row(batch, pen, "storage", view.Archives());
        }
    }

    private static void Eyes(SpriteBatch batch, Vector2 pen, string label, float left, float right, float width, float row)
    {
        float scale = GUI.Scale;
        float bar   = (width - LabelWidth * scale) * 0.3f;
        Write(batch, pen, label, Quiet);
        pen.X += LabelWidth * scale;
        Bar(batch, pen, "L", left, bar, row);
        Bar(batch, pen + new Vector2(bar + 34f * scale, 0f), "R", right, bar, row);
    }

    private static void Bar(SpriteBatch batch, Vector2 pen, string side, float rate, float width, float row)
    {
        float scale = GUI.Scale;
        Write(batch, pen, side, Quiet);
        var start = pen + new Vector2(16f * scale, row * 0.25f);
        var full  = new Vector2(width, row * 0.45f);
        GUI.DrawRectangle(batch, start, full, Quiet * 0.3f, isFilled: true);
        GUI.DrawRectangle(batch, start, new Vector2(width * Math.Clamp(rate / TopRateHz, 0f, 1f), full.Y), Amber, isFilled: true);
    }

    private static void Graph(SpriteBatch batch, Vector2 corner, Vector2 size, BrainView view)
    {
        GUI.DrawRectangle(batch, corner, size, Quiet * 0.2f, isFilled: true);
        Vector2 previous = default;
        for (int i = 0; i < BrainView.HistoryLength; ++i)
        {
            float height = Math.Clamp(view.History(i) / TopRateHz, 0f, 1f) * size.Y;
            var point    = corner + new Vector2(size.X * i / (BrainView.HistoryLength - 1), size.Y - height);
            if (i > 0)
            {
                GUI.DrawLine(batch, previous, point, Amber, 0f, 2f);
            }

            previous = point;
        }
    }

    private static string Fit(string name, float width) => ToolBox.LimitString(name, GUIStyle.SmallFont, (int)width).Value;

    private static void Row(SpriteBatch batch, Vector2 pen, string label, string text)
    {
        Write(batch, pen, label, Quiet);
        Write(batch, pen + new Vector2(LabelWidth * GUI.Scale, 0f), text, Bright);
    }

    private static void Write(SpriteBatch batch, Vector2 position, string text, Color color)
        => GUI.DrawString(batch, position, text, color, null, 0, GUIStyle.SmallFont);
}
