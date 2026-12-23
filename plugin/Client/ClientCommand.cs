using System;
using System.Text;

namespace FlyBrainTrauma;

internal enum HudMode
{
    Toggle,
    Compact,
    Detailed,
    Matrix,
    Focus,
    Next,
    Previous,
    Off
}

internal static class ClientCommand
{
    public const string Name = "fbt";

    public static HudMode? Hud(string[] args)
    {
        if (args.Length is < 2 or > 3 || !args[0].Equals("debug", StringComparison.OrdinalIgnoreCase) ||
            !args[1].Equals("hud", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return args.Length == 2 ? HudMode.Toggle : args[2].ToLowerInvariant() switch
        {
            "compact" => HudMode.Compact,
            "detailed" or "all" or "population" => HudMode.Detailed,
            "focus" => HudMode.Focus,
            "next" => HudMode.Next,
            "prev" => HudMode.Previous,
            "matrix" => HudMode.Matrix,
            "off" => HudMode.Off,
            _ => null
        };
    }

    public static string Relay(string[] args)
    {
        var command = new StringBuilder(Name);
        foreach (string arg in args)
        {
            command.Append(' ');
            if (arg.IndexOfAny([' ', '"', '\\']) < 0)
            {
                command.Append(arg);
            }
            else
            {
                command.Append('"').Append(arg.Replace("\\", "\\\\").Replace("\"", "\\\"")).Append('"');
            }
        }

        return command.ToString();
    }
}
