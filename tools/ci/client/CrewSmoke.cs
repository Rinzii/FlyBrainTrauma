using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Networking;
using Barotrauma.Plugins;
using FlyBrainTrauma;
using HarmonyLib;

internal static class CrewSmoke
{
    internal static void Check(string[] args)
    {
        var version = Wire.RoundTrip(VersionMessage.Current);
        if (version.Format != OverlayFormat.Number || version.Version != OverlayFormat.Version ||
            OverlayHeader.Version != 0 || Enum.GetValues<OverlayHeader>().Max() != OverlayHeader.Last || (int)OverlayHeader.Last != 255)
        {
            throw new InvalidDataException("The overlay version message must never change");
        }

        var watch = Wire.RoundTrip(new WatchRequest { On = true, Matrix = true, Page = 21 });
        if (!watch.On || !watch.Matrix || watch.Focus || watch.Page != 21)
        {
            throw new InvalidDataException("HUD request changed");
        }

        float[] values = Enumerable.Range(0, CrewStream.MaxValues).Select(i => i * 0.125f).ToArray();
        var packet = Wire.RoundTrip(new PopulationMessage { Frame = 150, First = 8, Total = 12, Watched = 51, Values = values });
        if (packet.Frame != 150 || packet.First != 8 || packet.Total != 12 || packet.Watched != 51 || !packet.Values.SequenceEqual(values))
        {
            throw new InvalidDataException("Crew telemetry changed in transit");
        }

        var headroom = new ComputeSetting("fbt.reserve", "Game headroom", 75, 25);

        if (headroom.Value != 25 || headroom.PendingValue != 25)
        {
            throw new InvalidDataException("Game headroom did not default to 25 percent");
        }

        var setting = new ComputeSetting("fbt.threads", "GPU threads", 1024, 0, (0, "Auto"), (256, "256"));
        var xml = new XElement("Setting", new XAttribute("value", 256));
        setting.Load(xml);
        if (setting.Value != 256 || setting.PendingValue != 256 || !setting.ShowInUI || setting.SyncMode != SettingSyncMode.ServerAuthority)
        {
            throw new InvalidDataException("Compute setting did not load");
        }

        var wire = new ReadWriteMessage();
        setting.WriteMessage(wire);
        wire.WriteInt32(257);
        wire.BitPosition = 0;
        setting.ResetToDefault();
        setting.ReadMessage(wire);
        setting.ReadMessage(wire);
        var saved = new XElement("Setting");
        setting.Save(saved);
        if ((int?)saved.Attribute("value") != 256)
        {
            throw new InvalidDataException("Bad or lost workgroup size");
        }

        setting.Load(new XElement("Setting", new XAttribute("value", -3)));
        if (setting.Value != 0)
        {
            throw new InvalidDataException("Invalid workgroup accepted");
        }

        var credit = new CreditSetting();
        if (!credit.ShowInUI || credit.SyncMode != SettingSyncMode.NoSync || credit.ShouldSave() || new Uri(CreditSetting.Profile).Host != "github.com")
        {
            throw new InvalidDataException("The credit is not a plain local settings row");
        }

        CheckPay();
        CheckSolo();
        CheckTransfer(args[0]);
        foreach (string path in args.Skip(2))
        {
            Replay(path);
        }
    }

    private static void CheckPay()
    {
        var payroll = Wire.RoundTrip(new PayrollMessage { Flies = [7, 901] });
        if (!payroll.Flies.SequenceEqual(new ushort[] { 7, 901 }) || Wire.RoundTrip(new PayrollMessage { Flies = [] }).Flies.Length != 0)
        {
            throw new InvalidDataException("Fly payroll changed in transit");
        }

        CrewPay.Open(new Harmony("FlyBrainTrauma.Smoke"));
        var bot = AccessTools.PropertyGetter(typeof(Character), nameof(Character.IsBot));
        var crew = AccessTools.Method(typeof(GameSession), nameof(GameSession.GetSessionCrewCharacters));
        foreach (var (screen, original, replacement, count) in new[]
        {
            ("CreateWalletCrewFrame", bot, nameof(CrewPay.Walletless), 2),
            ("SelectElement", bot, nameof(CrewPay.Walletless), 1),
            ("CreateWalletFrame", crew, nameof(CrewPay.Payees), 1)
        })
        {
            var code = PatchProcessor.GetCurrentInstructions(AccessTools.Method(typeof(TabMenu), screen));
            int swapped = code.Count(step => step.Calls(AccessTools.Method(typeof(CrewPay), replacement)));
            if (swapped != count || code.Any(step => step.Calls(original)))
            {
                throw new InvalidDataException($"{screen} has {swapped} fly wallet checks instead of {count}");
            }
        }

        SoloPay.Open(new Harmony("FlyBrainTrauma.Smoke.Solo"));
        foreach (var (type, method) in new[] { (typeof(Mission), "CalculateFinalReward"), (typeof(TabMenu), "SelectElement") })
        {
            var patches = Harmony.GetPatchInfo(AccessTools.Method(type, method));
            if (patches is null || patches.Postfixes.Count(patch => patch.owner == "FlyBrainTrauma.Smoke.Solo") != 1)
            {
                throw new InvalidDataException($"Single player pay does not reach {method}");
            }
        }
    }

    private static void CheckSolo()
    {
        using (var lines = typeof(SoloCrew).Assembly.GetManifestResourceStream("FlyBrainTrauma.lines.tsv"))
        {
            if (lines is not { Length: > 0 })
            {
                throw new InvalidDataException("The client has no crew dialogue for single player");
            }
        }

        SoloCrew.UseServerLibrary();
        Console.WriteLine($"backends    {Backends.Supported:b5}");
        for (int saved = 0; saved < 5; ++saved)
        {
            var settings = new ComputeSettings(new SavedBackend(saved), (_, _) => true, message => throw new InvalidDataException(message));
            int expected = Backends.Offers(Backends.Supported, saved) ? saved : 0;
            if (settings.Backend.Value != expected || settings.Supported.ShowInUI)
            {
                throw new InvalidDataException($"Saved backend {saved} became {settings.Backend.Value}");
            }

            var wire = new ReadWriteMessage();
            wire.WriteInt32(0b10010);
            wire.BitPosition = 0;
            settings.Supported.ReadMessage(wire);
            wire.BitPosition = 0;
            wire.WriteInt32(saved);
            wire.BitPosition = 0;
            settings.Backend.ReadMessage(wire);
            if (settings.Supported.Value != 0b10010 || settings.Backend.Value != saved)
            {
                throw new InvalidDataException("The server's backends were lost");
            }
        }
    }

    private static void CheckTransfer(string game)
    {
        const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        foreach (var (type, name) in new[]
        {
            (typeof(TabMenu), "infoFrameHolder"), (typeof(Mission), "finalReward"), (typeof(CampaignMode), "Bank"), (typeof(CampaignMode), "MaxMoney"),
            (typeof(Wallet), "TryDeduct"), (typeof(Wallet), "Give"), (typeof(GUITextBlock), "TextGetter"), (typeof(GUIComponent), "SpriteEffects"),
            (typeof(GUINumberInput), "IntValue"), (typeof(GUINumberInput), "MaxValueInt"), (typeof(GUINumberInput), "OnValueChanged"),
            (typeof(GUINumberInput), "OnValueEntered")
        })
        {
            if (type.GetMember(name, any).Length == 0)
            {
                throw new InvalidDataException($"The fly wallet transfer needs {type.Name}.{name}");
            }
        }

        var texts = XDocument.Load(Path.Combine(game, "Content/Texts/English/EnglishVanilla.xml")).Root!;
        var styles = XDocument.Load(Path.Combine(game, "Content/UI/style.xml")).Root!;
        string[] missing = new[] { "crewwallet.bank", "crewwallet.transfer.tooltip", "reset", "confirm" }.Where(tag => texts.Element(tag) == null)
            .Concat(new[] { "UIToggleButtonVertical", "GUIButtonTransferArrow", "VerticalLine", "GUIButtonFreeScale" }.Where(style => styles.Element(style) == null))
            .ToArray();
        if (missing.Length != 0)
        {
            throw new InvalidDataException($"The game has no {string.Join(", ", missing)}");
        }

        var bank = new Wallet(Option<Character>.None()) { Balance = 500 };
        var fly = new Wallet(Option<Character>.None()) { Balance = 20 };
        var full = new Wallet(Option<Character>.None()) { Balance = CampaignMode.MaxMoney - 10 };
        var moves = new (Wallet From, Wallet To, int Amount, bool Moved)[]
        {
            (bank, fly, 120, true), (fly, bank, 40, true), (fly, bank, 101, false), (bank, fly, 0, false), (fly, bank, 0, false),
            (bank, fly, -50, false), (fly, bank, -50, false), (fly, bank, 100, true), (fly, bank, 100, false), (bank, fly, 300, true),
            (bank, fly, 300, false), (bank, full, 11, false), (bank, full, 10, true)
        };
        foreach (var (from, to, amount, moved) in moves)
        {
            int total = from.Balance + to.Balance;
            int expected = from.Balance - (moved ? amount : 0);
            if (SoloPay.Move(from, to, amount) != moved || from.Balance != expected || from.Balance + to.Balance != total)
            {
                throw new InvalidDataException($"Moving {amount} left {from.Balance} and {to.Balance}");
            }
        }

        if (bank.Balance != 210 || fly.Balance != 300 || full.Balance != CampaignMode.MaxMoney)
        {
            throw new InvalidDataException($"The transfers ended with {bank.Balance}, {fly.Balance} and {full.Balance}");
        }

        Console.WriteLine($"transfers   {moves.Length} moves");
    }

    private sealed class SavedBackend(int backend) : ISettingsService
    {
        private readonly List<ISetting> settings = new();

        public ContentPackage ContentPackage => throw new NotSupportedException();
        public string SaveFolder => throw new NotSupportedException();
        public SettingOverrideUIDelegate? OverrideUI { get; set; }
        public IEnumerable<ISetting> RegisteredSettings => settings;

        public void RegisterSetting(ISetting setting) => settings.Add(setting);
        public T? RetrieveSetting<T>(Identifier identifier) where T : ISetting => throw new NotSupportedException();
        public void Load() => settings.Single(setting => setting.Identifier == "fbt.backend").Load(new XElement("Setting", new XAttribute("value", backend)));

        public void Save()
        {
        }

        public void Dispose()
        {
        }
    }

    private static void Replay(string path)
    {
        using var input = new BinaryReader(File.OpenRead(path));
        var crew = new CrewViews();
        var counts = new Dictionary<ushort, Totals>();
        while (input.BaseStream.Position < input.BaseStream.Length)
        {
            int bits = input.ReadInt32();
            byte[] bytes = input.ReadBytes((bits + 7) / 8);
            var wire = new ReadWriteMessage(bytes, 0, bits, false);
            var packet = INetSerializableStruct.Read<PopulationMessage>(wire);
            if (!crew.Receive(packet.Frame, packet.First, packet.Total, packet.Watched, packet.Values))
            {
                throw new InvalidDataException($"Invalid packet {packet.Frame}");
            }

            for (int i = 0; i < packet.Values.Length / CrewStream.Width; ++i)
            {
                BrainView view = crew[packet.First % CrewStream.PageSize + i];
                if (!counts.TryGetValue(view.Bot, out var total))
                {
                    counts.Add(view.Bot, total = new Totals());
                }

                total.Add(view);
            }
        }

        foreach (var (bot, total) in counts)
        {
            Console.WriteLine($"{bot} {total.Windows} windows {total.Steps} steps {total.Spikes} spikes, LC4 {total.Lc4:F2} LPLC2 {total.Lplc2:F2} Hz, GF {total.Giant}, friendly drives {total.Friendly}, left {total.Left} right {total.Right}");
        }

        if (counts.Count != crew.Total || counts.Values.Any(t => t.Windows < 2 || t.Steps == 0 || t.Spikes == 0 || t.Friendly != 0) ||
            !counts.Values.Any(t => t.Giant > 0 && t.Lc4 > 0 && t.Lplc2 > 0 && t.Left > 0 && t.Right > 0))
        {
            throw new InvalidDataException("Missing or spurious threat response");
        }
    }

    private sealed class Totals
    {
        public int Windows;
        public ulong Steps;
        public ulong Spikes;
        public float Lc4;
        public float Lplc2;
        public float Giant;
        public int Friendly;
        public int Left;
        public int Right;
        private ulong last;

        public void Add(BrainView view)
        {
            if (!view.HasBot || last != 0 && view.Step != last + (ulong)view[Signal.Steps])
            {
                throw new InvalidDataException($"Non-contiguous steps #{view.Bot} frame {view.Frame} {last} + {view[Signal.Steps]} != {view.Step}");
            }

            last = view.Step;
            ++Windows;
            Steps += (ulong)view[Signal.Steps];
            Spikes += (ulong)view[Signal.Spikes];
            Giant += view[Signal.GiantSpikes];
            Lc4 = Math.Max(Lc4, view.Lc4Peak);
            Lplc2 = Math.Max(Lplc2, view.Lplc2Peak);
            if (view.Frame <= 99 && (view.Lc4Peak > 0 || view.Lplc2Peak > 0))
            {
                ++Friendly;
            }

            if (view[Readout.Lc4LeftHz] > 0)
            {
                ++Left;
            }

            if (view[Readout.Lc4RightHz] > 0)
            {
                ++Right;
            }
        }
    }
}
