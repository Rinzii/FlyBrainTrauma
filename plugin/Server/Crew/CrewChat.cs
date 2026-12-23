using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace FlyBrainTrauma;

[Flags]
internal enum SpeechContext
{
    Near = 1,
    Visible = 2,
    Friendly = 4,
    Fly = 8,
    Electrical = 16,
    Urgent = 32,
    Combat = 64,
    Audience = 128,
    DeadNearby = 256,
    Male = 512
}

internal sealed class CrewChat
{
    private sealed record Line(string Key, string Speaker, string Recipient, SpeechContext Requires,
        SpeechContext Excludes, Moment Evidence, double Weight, ulong Cooldown, string Text);

    private const ulong CrewPause = 35 * 60;
    private static readonly Dictionary<Moment, List<Line>> Lines = Load();
    private readonly Dictionary<string, (ulong Update, ulong Cooldown)> repeats = new();
    private ulong? lastSpoken;

    private static Dictionary<Moment, List<Line>> Load()
    {
        using var stream = typeof(CrewChat).Assembly.GetManifestResourceStream("FlyBrainTrauma.lines.tsv")
            ?? throw new FileNotFoundException("Missing embedded dialogue/lines.tsv");
        using var reader = new StreamReader(stream);
        var columns = reader.ReadLine()!.Split('\t');
        var lines = new Dictionary<Moment, List<Line>>();
        while (reader.ReadLine() is { } row)
        {
            var fields = row.Split('\t');
            string Field(string name) => fields[Array.IndexOf(columns, name)];
            SpeechContext Flags(string name) => Field(name) is { Length: > 0 } flags ? Enum.Parse<SpeechContext>(flags) : default;

            var line = new Line(Field("group") is { Length: > 0 } group ? group : Field("id"),
                Field("speaker"), Field("recipient"), Flags("requires"), Flags("excludes"),
                Field("evidence") is { Length: > 0 } evidence ? Enum.Parse<Moment>(evidence) : Moment.Quiet,
                double.Parse(Field("weight"), CultureInfo.InvariantCulture),
                uint.Parse(Field("cooldown"), CultureInfo.InvariantCulture) * 60UL, Field("text"));

            foreach (string name in Field("triggers").Split(','))
            {
                var trigger = Enum.Parse<Moment>(name);
                if (!lines.TryGetValue(trigger, out var choices))
                {
                    lines.Add(trigger, choices = new());
                }

                choices.Add(line);
            }
        }

        return lines;
    }

    public string? Claim(Moment moment, ulong update, Random chance, SpeechContext context = default,
        string speaker = "", string recipient = "", Moment evidence = Moment.Quiet)
    {
        if (lastSpoken is { } spoken && update - spoken < CrewPause ||
            !Lines.TryGetValue(moment, out var choices))
        {
            return null;
        }

        Line? selected = null;
        double total = 0;
        foreach (var line in choices)
        {
            if (line.Speaker.Length != 0 && line.Speaker != speaker ||
                line.Recipient.Length != 0 && line.Recipient != recipient ||
                line.Evidence != Moment.Quiet && line.Evidence != evidence ||
                (context & line.Requires) != line.Requires || (context & line.Excludes) != 0 ||
                repeats.TryGetValue(line.Key, out var previous) && update - previous.Update < previous.Cooldown)
            {
                continue;
            }

            total += line.Weight;
            if (selected == null || chance.NextDouble() * total < line.Weight)
            {
                selected = line;
            }
        }

        if (selected == null)
        {
            return null;
        }

        lastSpoken = update;
        repeats[selected.Key] = (update, selected.Cooldown);
        return selected.Text;
    }
}
