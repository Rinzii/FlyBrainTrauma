using System;
using Barotrauma;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace FlyBrainTrauma;

internal sealed class MatrixPanel
{
    private static readonly Color Background = new(8, 12, 18, 238);
    private static readonly Color Ink = new(227, 235, 242);
    private static readonly Color Quiet = new(164, 180, 196);
    private static readonly Color Neutral = new(43, 56, 67);
    private static readonly Color Positive = new(243, 173, 70);
    private static readonly Color Negative = new(85, 185, 239);

    private readonly string[] labels = new string[10];
    private readonly string[] rates = new string[10];
    private MatrixMessage? frame;
    private string sample = "";
    private string summary = "";
    private string detail = "";
    private int selected = -1;

    public void Clear() => frame = null;

    public void Track(BrainView view)
    {
        if (frame is { } last && (!Matches(view, last) || view[Readout.BrainSeconds] > last.End / 2000f + 2f))
        {
            Clear();
        }
    }

    private static bool Matches(BrainView view, MatrixMessage message) =>
        view.HasBot && message.Bot == view.Bot && message.Epoch == (uint)view[Readout.Epoch];

    public void Receive(BrainView view, MatrixMessage message)
    {
        if (!Matches(view, message) || message.End <= message.Start || frame is { } last && message.End <= last.End)
        {
            return;
        }

        int n = Math.Min(10, (int)message.Varying);
        if (message.Varying > 512 || message.BodyIds?.Length != n || message.Indices?.Length != n ||
            message.Rates?.Length != n || message.Coefficients?.Length != n * n)
        {
            return;
        }

        frame = message;
        selected = -1;
        string backend = message.Backend switch { 4 => "MPS", 2 => "hipBLAS", _ => "CPU" };
        sample = $"{message.Start / 2000.0:F2} to {message.End / 2000.0:F2} s    {backend} {message.Milliseconds:F1} ms    {message.Missed} missed samples";
        string mean = message.Varying > 1 ? $"{message.MeanAbsolute:F3}" : "undefined";
        summary = $"{message.Varying}/512 varying cells    mean |r| {mean}    {n} shown by rate";
        for (int i = 0; i < n; ++i)
        {
            string side = message.Indices[i] < 256 ? "L" : "R";
            labels[i] = $"{i + 1}   {side}   {message.BodyIds[i]}";
            rates[i] = $"{message.Rates[i]:0.0}";
        }
    }

    public void Draw(SpriteBatch batch, BrainView view)
    {
        float scale = GUI.Scale;
        float row = Math.Max(22f * scale, GUIStyle.SmallFont.MeasureString("Ag").Y + 3f * scale);
        float pad = 9f * scale;
        float left = 237f * scale;
        float width = left + row * 10 + 2f * pad;
        var origin = new Vector2(Math.Max(pad, GameMain.GraphicsWidth - width - pad), GameMain.GraphicsHeight * 0.15f);
        if (frame is not { } shown)
        {
            string status = view.HasBot ? "Kenyon cells    Waiting for 120 consecutive samples" : view.Standby();
            GUI.DrawString(batch, origin, status, Quiet, Background, 6, GUIStyle.SmallFont);
            return;
        }

        int n = shown.BodyIds.Length;
        float height = (Math.Max(1, n) + 6) * row + 2f * pad;
        origin.Y = Math.Clamp(origin.Y, 0f, Math.Max(0f, GameMain.GraphicsHeight - height));
        GUI.DrawRectangle(batch, origin, new Vector2(width, height), Background, isFilled: true);
        origin += new Vector2(pad);
        Write(batch, origin, "KCg-m    Pearson r of spike counts per slice", Ink);
        Write(batch, origin + new Vector2(0, row), sample, Quiet);
        Write(batch, origin + new Vector2(0, 2 * row), summary, Ink);
        if (n == 0)
        {
            Write(batch, origin + new Vector2(0, 4 * row), "No variation. Correlation is undefined.", Quiet);
            return;
        }

        var grid = origin + new Vector2(left, 4 * row);
        Write(batch, new Vector2(origin.X, grid.Y - row), "#    side   MaleCNS body ID", Quiet);
        Write(batch, grid - new Vector2(54f * scale, row), "Hz", Quiet);
        var cursor = PlayerInput.MousePosition - grid;
        int x = (int)MathF.Floor(cursor.X / row);
        int y = (int)MathF.Floor(cursor.Y / row);
        for (int i = 0; i < n; ++i)
        {
            float top = grid.Y + row * i;
            Write(batch, new Vector2(origin.X, top), labels[i], i == y ? Positive : Ink);
            Write(batch, new Vector2(grid.X - 54f * scale, top), rates[i], Quiet);
            Write(batch, new Vector2(grid.X + row * i + 2, grid.Y - row), Numbers[i], i == x ? Positive : Quiet);

            for (int j = 0; j < n; ++j)
            {
                float r = shown.Coefficients[i * n + j];
                var color = Color.Lerp(Neutral, r < 0f ? Negative : Positive, MathF.Abs(r));
                GUI.DrawRectangle(batch, new Vector2(grid.X + row * j, top), new Vector2(row - 1), color, isFilled: true);
            }
        }

        var legend = new Vector2(origin.X, grid.Y + n * row);
        Write(batch, legend, "-1   inverse", Negative);
        Write(batch, legend + new Vector2(125f * scale, 0), "0   uncorrelated", Quiet);
        Write(batch, legend + new Vector2(300f * scale, 0), "+1   positive", Positive);

        bool hover = x >= 0 && x < n && y >= 0 && y < n;
        if (hover && selected != y * n + x)
        {
            selected = y * n + x;
            detail = $"#{y + 1} and #{x + 1}    r = {shown.Coefficients[selected]:+0.0000;-0.0000;0.0000}";
        }

        Write(batch, legend + new Vector2(0, row), hover ? detail : "Hover a pair. Correlation does not establish a synapse.", Ink);
    }

    private static readonly string[] Numbers = ["1", "2", "3", "4", "5", "6", "7", "8", "9", "10"];

    private static void Write(SpriteBatch batch, Vector2 point, string text, Color color)
        => GUI.DrawString(batch, point, text, color, null, 0, GUIStyle.SmallFont);
}
