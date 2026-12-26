using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace FlyBrainTrauma;

internal sealed class FlyBrainCommand
{
    public const string Name = "fbt";
    public const string Help = "fbt debug <command>, test scene [scenario], test [status|undo], bind [name|all|auto [on|off|status]], auto [on|off], reset <name|all>, release [name|all], mute [name|all], unmute [name|all], status [name], watch <name>, save|load <name|all>, export|import|memory <name>, learning <on|off>, foresight [on|off], leisure [on|off], backend [auto], benchmark [full|status|cancel|apply|reset], profile [on|off|status|save|reset], regions [on|off|status]";

    private readonly FlyCrew crew;
    private readonly ComputeSettings settings;

    public FlyBrainCommand(FlyCrew crew, ComputeSettings settings)
    {
        this.crew = crew;
        this.settings = settings;
    }

    public string Run(string[] args, bool host = true, bool administrator = false)
    {
        string action = args.Length == 0 ? "status" : args[0].ToLowerInvariant();
        bool debug = action == "debug";
        if (debug)
        {
            action = args.Length > 1 ? args[1].ToLowerInvariant() : "";
            if (action == "hud" && args.Length == 2)
            {
                return "Run fbt debug hud in the client console.";
            }

            if (action == "brain" && args.Length > 2 && args[2].Equals("reset", StringComparison.OrdinalIgnoreCase))
            {
                action = "rouse";
            }

            bool view = action == "jobs" || CrewBrain.Views.Contains(action);
            if (!view && action is not ("jobtest" or "measure" or "undo" or "rouse") || action == "undo" && args.Length > 2 || action == "rouse" && args.Length < 4)
            {
                return JobTest.Help;
            }

            if (action == "rouse" && !host && !administrator)
            {
                return "Only server administrators can reset crew brains.";
            }

            if (!host && !view && action != "rouse")
            {
                return "Use the server console or host account to run job tests.";
            }
        }

        if (action == "test")
        {
            return host ? crew.TestScene(args[1..]) : "Use the server console or host account to run test scenes.";
        }

        string name = string.Join(' ', args.Skip(action == "rouse" ? 3 : debug ? 2 : 1)).Trim();
        if (action == "benchmark" || action == "backend" && name.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            if (!host && !administrator)
            {
                return "Only server administrators can calibrate the server.";
            }

            return crew.Calibration.Command(action == "backend" ? "auto" : name.ToLowerInvariant(), crew.BrainCount);
        }

        if (action == "backend")
        {
            return $"{crew.Device} {crew.Calibration.Summary}";
        }

        if (action == "profile")
        {
            return ServerCost.Profile.Run(name.ToLowerInvariant());
        }

        if (action == "regions")
        {
            string mode = name.ToLowerInvariant();
            if (mode is not ("on" or "off" or "status" or ""))
            {
                return Help;
            }

            if (mode is "on" or "off")
            {
                crew.SetRegional(mode == "on");
            }

            return crew.RegionalStatus;
        }

        if (action == "bind" && args.Length >= 2 && args[1].Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            if (args.Length > 3)
            {
                return Help;
            }

            string choice = args.Length == 3 ? args[2].ToLowerInvariant() : "on";

            if (choice == "status")
            {
                return AutoStatus;
            }

            if (choice is not ("on" or "off"))
            {
                return Help;
            }

            if (!host)
            {
                return "Use the server console or host account to change world binding.";
            }

            crew.SetAutomatic(choice == "on" ? BindingMode.World : BindingMode.Off);
            return AutoStatus;
        }

        if (action == "auto")
        {
            switch (name.ToLowerInvariant())
            {
                case "on":
                    crew.SetAutomatic(BindingMode.Crew);
                    break;
                case "off":
                    crew.SetAutomatic(BindingMode.Off);
                    break;
                case "":
                    break;
                default:
                    return Help;
            }

            return AutoStatus;
        }

        if (action == "learning")
        {
            string mode = name.ToLowerInvariant();
            if (mode is not ("on" or "off" or ""))
            {
                return Help;
            }

            if (mode.Length != 0)
            {
                crew.SetLearning(mode == "on");
            }

            return crew.Learning ? "learning on" : "learning off, existing synaptic changes frozen";
        }

        if (action == "foresight")
        {
            string mode = name.ToLowerInvariant();
            if (mode is not ("on" or "off" or ""))
            {
                return Help;
            }

            if (mode.Length != 0)
            {
                crew.Foresight = mode == "on";
            }

            return crew.Foresight ? "foresight on" : "foresight off, offers keep their own strength";
        }

        if (action == "leisure")
        {
            string mode = name.ToLowerInvariant();
            if (mode is not ("on" or "off" or ""))
            {
                return Help;
            }

            if (mode.Length != 0)
            {
                crew.Leisure = mode == "on";
                settings.Pastimes.Set(crew.Leisure ? 1 : 0);
            }

            return crew.Leisure ? "leisure on, off-duty flies choose their own pastimes" : "leisure off";
        }

        if (!debug && action is not ("bind" or "release" or "reset" or "mute" or "unmute" or "status" or "watch" or "save" or "load" or "export" or "import" or "memory") ||
            action is "reset" or "save" or "load" or "export" or "import" or "memory" && name.Length == 0)
        {
            return Help;
        }

        var bots = (action == "bind" ? FlyCrew.Candidates() : crew.Bound).ToList();
        bool all = name.Length == 0 || name.Equals("all", StringComparison.OrdinalIgnoreCase);
        AICharacter? bot = null;
        if (!all)
        {
            var matches = bots.Where(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count == 0)
            {
                matches = bots.Where(c => c.Name.Contains(name, StringComparison.OrdinalIgnoreCase)).ToList();
            }

            if (matches.Count != 1)
            {
                return $"{matches.Count} bots match \"{name}\". {Names(bots)}";
            }

            bot = matches[0];
        }

        if (debug)
        {
            if (action != "undo" && bots.Count == 0)
            {
                return "No crew bound. Use fbt bind all first.";
            }

            return crew.DebugJobs(action, bot == null ? bots : [bot]);
        }

        switch (action)
        {
            case "bind":
                if (name.Length == 0 || bots.Count == 0)
                {
                    return Names(bots);
                }

                return bot == null ? string.Join("\n", bots.Select(crew.Bind)) : crew.Bind(bot);
            case "release":
                crew.Release(bot);
                return bot != null ? $"released {bot.Name}" : $"released {bots.Count} crew bots";
            case "memory" when bot != null:
                return crew.Memory(bot);
            case "save":
            case "load":
            case "export" when bot != null:
            case "import" when bot != null:
                try
                {
                    crew.Persist(bot, action);
                    return $"queued {action} for {bot?.Name ?? $"{bots.Count} crew brains"}";
                }
                catch (Exception e)
                {
                    return $"Could not queue {action} ({e.Message})";
                }
            case "reset":
                try
                {
                    crew.Reset(bot);
                    return bot != null ? $"reset {bot.Name}'s fly brain" : $"reset {bots.Count} crew brains";
                }
                catch (Exception e)
                {
                    return $"Fly brain reset failed: {e.Message}";
                }
            case "mute":
            case "unmute":
                crew.Mute(bot, action == "mute");
                return $"{bot?.Name ?? "all crew brains"} {action}d";
            case "status":
                if (bot != null)
                {
                    return crew.Status(bot);
                }

                string status = bots.Count == 0 ? "no crewmate is bound" : string.Join("\n", bots.Select(crew.Status));
                return $"{AutoStatus}\n{status}";
            case "watch" when bot != null:
                crew.Watch(bot);
                return $"watching {bot.Name} on the HUD. Use fbt debug hud to toggle it.";
            default:
                return Help;
        }
    }

    private string AutoStatus => crew.Binding switch
    {
        BindingMode.World => $"auto on, checking the world every 0.5 s, {crew.BrainCount}/{BrainBatch.MaxBrains} bound",
        BindingMode.Crew => "auto on",
        _ => "auto off"
    };

    private static string Names(List<AICharacter> bots)
        => bots.Count == 0 ? "there are no crew bots" : "crew bots: " + string.Join(", ", bots.Select(static c => c.Name));
}
