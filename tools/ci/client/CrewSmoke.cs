using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Networking;
using Barotrauma.Plugins;
using FlyBrainTrauma;

internal static class CrewSmoke
{
    internal static void Check(string[] args)
    {
        var inspect = Wire.RoundTrip(new InspectRequest { Page = 21, Focus = true });
        if (!inspect.Focus || inspect.Page != 21)
        {
            throw new InvalidDataException("HUD page request changed");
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

        foreach (string path in args.Skip(2))
        {
            Replay(path);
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
            if (!view.HasBot || !view.HasActivity || last != 0 && view.Step != last + (ulong)view[Signal.Steps])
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
