using System;
using Barotrauma;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace FlyBrainTrauma;

internal static partial class BrainPanel
{
    private static readonly Color ActivityInk = new(94, 212, 247);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<BrainView, Labels> captions = new();
    private static uint statusFrame;
    private static bool stale;
    private static HudMode lastMode;
    private static string status = "";

    public static void Draw(SpriteBatch batch, CrewViews crew, HudMode mode)
    {
        if (crew.Count == 0)
        {
            GUI.DrawString(batch, new Vector2(20f, GameMain.GraphicsHeight * 0.2f), crew[0].Standby(), Quiet, Background, 6, GUIStyle.SmallFont);
            return;
        }

        float scale = GUI.Scale;
        float row = GUIStyle.SmallFont.MeasureString("Ag").Y + 2f * scale;
        var grid = CrewGrid.Fit(crew.Count, GameMain.GraphicsWidth, GameMain.GraphicsHeight, scale, row, mode == HudMode.Compact);
        var size = new Vector2(grid.Width, grid.Height);
        float room = size.X - 2f * grid.Gap;
        for (int i = 0; i < crew.Count; ++i)
        {
            var view = crew[i];
            bool selected = crew.Watched != 0 && crew.Watched == view.Bot;
            if (selected && view.HasBot)
            {
                MarkGoal(batch, view);
            }

            var (x, y) = grid.Position(i);
            var corner = new Vector2(MathF.Round(x), MathF.Round(y));
            GUI.DrawRectangle(batch, corner, size, Background, isFilled: true);
            var ink = view.IsStale || view.Waiting ? Threat : selected ? Go : ActivityInk;
            GUI.DrawRectangle(batch, corner, new Vector2(2f * scale, size.Y), ink, isFilled: true);

            var labels = captions.GetValue(view, static _ => new Labels());
            labels.Update(view, room, grid.Lines, selected);
            var pen = corner + new Vector2(grid.Gap);
            for (int line = 0; line < grid.Lines; ++line)
            {
                if (line == labels.ActivityRow || line == labels.EscapeRow)
                {
                    Trace(batch, pen, new Vector2(room, row - 2f * scale), view, line == labels.ActivityRow);
                }
                else
                {
                    Write(batch, pen, labels.Text[line], labels.Ink[line]);
                }

                pen.Y += row;
            }
        }

        var first = crew[0];
        if (first.Frame != statusFrame || first.IsStale != stale || mode != lastMode)
        {
            statusFrame = first.Frame;
            stale = first.IsStale;
            lastMode = mode;
            string pages = crew.Pages > 1 ? $"   {crew.Page + 1}/{crew.Pages}   fbt debug hud next | prev" : "";
            string load = first[Readout.Backend] == 1 ? $"CPU   worker cap {first[Signal.Workers]:0}" : $"{first.Backend()}   {first.GpuTime()}";
            string showing = mode == HudMode.Focus ? "Focus   fbt debug hud all" : $"{crew.Total} bound";
            string regions = first[Readout.RegionalTotal] > crew.Total && mode != HudMode.Focus ?
                $"   {first.Regions()}   {first.Archives()}" : "";
            status = first.IsStale ? "FlyBrainTrauma   Signal lost" : $"{showing}   {load}{pages}{regions}";
        }

        var header = new Vector2(grid.Gap, Math.Max(0, grid.Top - row - grid.Gap));
        GUI.DrawString(batch, header, status, Bright, Background, 3, GUIStyle.SmallFont);
    }

    private static void MarkGoal(SpriteBatch batch, BrainView view)
    {
        if (Entity.FindEntityByID(view.Bot) is not Character bot || Screen.Selected?.Cam is not { } camera)
        {
            return;
        }

        Vector2 start = camera.WorldToScreen(bot.DrawPosition);
        if (Entity.FindEntityByID(view.Goal) is { } target && target != bot)
        {
            GUI.DrawLine(batch, start, camera.WorldToScreen(target.DrawPosition), Go, 0f, 1f);
        }

        if (Entity.FindEntityByID(view.Target) is Character threat)
        {
            GUI.DrawLine(batch, start, camera.WorldToScreen(threat.DrawPosition), Threat, 0f, 2f);
        }

        DrawArrow(batch, start, view[Readout.Walk]);
    }

    private static void Trace(SpriteBatch batch, Vector2 pen, Vector2 size, BrainView view, bool whole)
    {
        GUI.DrawRectangle(batch, pen, size, Quiet * 0.15f, isFilled: true);
        int start = BrainView.HistoryLength - view.Samples;
        float peak = Math.Max(1f, whole ? view.RatePeak : view.EscapePeak);
        var color = whole ? ActivityInk : Amber;
        Vector2 previous = default;
        for (int i = start; i < BrainView.HistoryLength; ++i)
        {
            float value = whole ? view.Activity(i) : view.History(i);
            float height = Math.Clamp(value / peak, 0f, 1f) * (size.Y - 2f);
            var point = pen + new Vector2(size.X * i / (BrainView.HistoryLength - 1), size.Y - 1f - height);
            if (i != start && !view.Gap(i))
            {
                GUI.DrawLine(batch, previous, point, color, 0f, Math.Max(1f, GUI.Scale));
            }

            previous = point;
        }
    }
}
