using System;

namespace FlyBrainTrauma;

internal readonly record struct CrewGrid(int Columns, int Lines, float Width, float Height, float Gap, float Top, float Screen)
{
    public static CrewGrid Fit(int count, float screen, float height, float scale, float row, bool compact)
    {
        float gap = 6f * scale;
        float top = Math.Min(52f * scale, height * 0.09f);
        float usable = height - top - Math.Min(108f * scale, height * 0.16f);
        int columns = Math.Min(count, 2);
        int maxColumns = Math.Clamp((int)((screen - gap) / (268f * scale + gap)), 2, 4);
        float space = Space(usable, count, columns, gap);
        while (space < row * 5f + 2f * gap && columns < maxColumns && columns < count)
        {
            ++columns;
            space = Space(usable, count, columns, gap);
        }

        float width = Math.Min(378f * scale, (screen - gap * (columns + 1)) / columns);
        int lines = Math.Max(1, (int)((space - 2f * gap) / row));
        lines = compact ? Math.Min(lines, 6) : lines >= 20 ? 20 : lines >= 12 ? 12 : lines >= 8 ? 8 : Math.Min(lines, 6);
        float panel = Math.Min(space, row * lines + 2f * gap);
        return new CrewGrid(columns, lines, width, panel, gap, top, screen);
    }

    private static float Space(float usable, int count, int columns, float gap)
        => (usable + gap) / ((count + columns - 1) / columns) - gap;

    public (float X, float Y) Position(int index)
    {
        int column = index % Columns;
        float inset = Gap + (column / 2) * (Width + Gap);
        float x = column % 2 == 0 ? Screen - inset - Width : inset;
        return (x, Top + (index / Columns) * (Height + Gap));
    }
}
