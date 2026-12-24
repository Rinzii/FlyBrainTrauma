using System;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace FlyBrainTrauma;

internal static partial class BrainPanel
{
    private sealed class Labels
    {
        private uint frame;
        private int lines;
        private float width;
        private bool stale;
        private bool waiting;
        private bool selected;
        private ushort botId;
        internal readonly string[] Text = new string[20];
        internal readonly Color[] Ink = new Color[20];
        internal int ActivityRow;
        internal int EscapeRow;

        internal void Update(BrainView view, float room, int rows, bool focus)
        {
            if (frame == view.Frame && lines == rows && width == room && stale == view.IsStale &&
                waiting == view.Waiting && selected == focus && botId == view.Bot)
            {
                return;
            }

            frame = view.Frame;
            lines = rows;
            width = room;
            stale = view.IsStale;
            waiting = view.Waiting;
            selected = focus;
            botId = view.Bot;
            ActivityRow = EscapeRow = -1;
            Array.Fill(Text, "");
            Array.Fill(Ink, Bright);

            if (!view.HasBot)
            {
                Put(0, view.HasServer ? $"#{botId}   Signal lost" : "Waiting for a reading", Threat);
                return;
            }

            var bot = Entity.FindEntityByID(view.Bot) as Character;
            string name = bot?.Name ?? $"Crew #{botId}";
            string job = bot?.Info?.Job?.Name.Value ?? "";
            string state = waiting ? "AWAITING STEP" : view[Signal.Steps] == 0 ? "NO NEW SLICE" : $"#{frame}";
            string rate = view[Signal.Steps] > 0 ? $"{view.Rate:N0} spikes/s" : "no new sample";
            bool recovering = view.RecoveryFlags != 0;
            if (recovering || view.Discharges > 0)
            {
                rate = $"{view.Recovery()}   {rate}";
            }

            string position = $"{view.Step:N0} steps";
            string title = selected ? $"* {name}" : name;
            if (lines <= 3)
            {
                Put(0, $"{title}   {rate}", waiting ? Threat : recovering ? Amber : Bright);
                if (lines >= 2)
                {
                    Put(1, $"{state}   {view.TaskName()}   {view.Decides()}", Quiet);
                }

                if (lines == 3)
                {
                    ActivityRow = 2;
                }

                return;
            }

            Put(0, $"{state}   {title}   {job}", waiting ? Threat : selected ? Go : Bright);
            Put(1, $"{view.TaskName()}   /   {view.Decides()}");
            if (lines < 7)
            {
                Put(2, $"{rate}   {position}", recovering ? Amber : ActivityInk);
                ActivityRow = 3;
                if (lines >= 5)
                {
                    Put(4, $"{Goal(view, bot)}   {view.Drives()}");
                }

                if (lines == 6)
                {
                    Put(5, $"GF {view[Readout.GiantFiberHz]:0.#} Hz   LC4 {view.Lc4Peak:0.#}   LPLC2 {view.Lplc2Peak:0.#} Hz peaks", Amber);
                }

                return;
            }

            Put(2, Goal(view, bot), Quiet);
            Put(3, $"Whole brain   {rate}   {view.HistorySeconds:0.0} s history", recovering ? Amber : ActivityInk);
            ActivityRow = 4;
            Put(5, $"Giant fiber   {view[Readout.GiantFiberHz]:0.#} Hz   peak {view.EscapePeak:0.#} Hz", Amber);
            EscapeRow = 6;

            if (lines == 8)
            {
                Put(7, $"Input peaks   LC4 {view.Lc4Peak:0.#}   LPLC2 {view.Lplc2Peak:0.#} Hz");
                return;
            }

            Put(7, Eyes("LC4", view[Readout.Lc4LeftHz], view[Readout.Lc4RightHz], view.Lc4Peak));
            Put(8, Eyes("LPLC2", view[Readout.Lplc2LeftHz], view[Readout.Lplc2RightHz], view.Lplc2Peak));
            Put(9, view.Drives());
            Put(10, $"{position}   {view[Signal.Spikes]:N0} spikes / {view[Signal.Steps] / 2f:0.#} ms", ActivityInk);
            Put(11, $"{view[Readout.Pairings]:N0} pairings   {view[Readout.ModifiedWeights]:N0} weights   {view[Readout.Speed]:0.00}x");
            if (lines == 12)
            {
                return;
            }

            string target = view.Target == 0 ? "none" : view.Sees((Entity.FindEntityByID(view.Target) as Character)?.Name);
            Put(12, $"In view {view[Signal.People]:0}   threat   {target}");
            Put(13, $"Task input   L {view[Signal.LeftCue]:0.00}   R {view[Signal.RightCue]:0.00}   contact {(view[Signal.Contact] > 0 ? "yes" : "no")}");
            Put(14, $"Turn spikes   L {view[Signal.LeftTurns]:0}   R {view[Signal.RightTurns]:0}   thrust peak {view[Signal.PeakThrust]:0.00}");
            string plasticity = view[Signal.Learning] > 0 ? "on" : "off";
            Put(15, $"Learning {plasticity}   reward {view[Signal.Reward]:0}   punishment {view[Signal.Punishment]:0}");
            Put(16, $"Weight sums   {view.Weights()}", Quiet);
            Put(17, $"{view.Pace()}   lag {view[Readout.BehindMs]:0} ms");
            Put(18, $"Slice {view[Signal.SliceMs]:0.00} ms   {view[Signal.Queued]:0} queued   wait {view[Readout.WaitMs]:0.00} ms");
            string device = view[Readout.Backend] == 1 ? $"CPU   worker cap {view[Signal.Workers]:0}" : view.Backend();
            Put(19, view[Signal.Fallback] > 0 ? $"{device}   fallback, see fbt backend" : device, view[Signal.Fallback] > 0 ? Amber : Go);
        }

        private void Put(int index, string text, Color? color = null)
        {
            Text[index] = Fit(text, width);
            Ink[index] = color ?? Bright;
        }

        private static string Eyes(string name, float left, float right, float peak)
            => $"{name} input   L {left:0.##}   R {right:0.##}   peak {peak:0.##} Hz";

        private static string Goal(BrainView view, Character? bot)
        {
            var target = Entity.FindEntityByID(view.Goal);
            string label = view.GoalName(GoalName(view, target));
            if (target == null || bot == null || target == bot)
            {
                return label;
            }

            float distance = Vector2.Distance(bot.WorldPosition, target.WorldPosition) * Physics.DisplayToRealWorldRatio;
            return $"{label}   {distance:0.0} m";
        }
    }
}
