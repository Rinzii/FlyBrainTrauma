using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Barotrauma;
using Barotrauma.Networking;
using Microsoft.Xna.Framework;

namespace CrewProbe;

internal sealed class HudProbe(string path) : IDisposable
{
    private readonly BinaryWriter packets = new(new FileStream(Path.ChangeExtension(path, "hud"), FileMode.CreateNew));
    private object? page;
    private object? request;
    private MethodInfo? capture;
    private MethodInfo? packet;
    private Vector2 origin;
    private Character? threat;

    internal void Record(int tick, object crew, AICharacter[] bots)
    {
        if (page == null)
        {
            var assembly = crew.GetType().Assembly;
            var type = assembly.GetType("FlyBrainTrauma.CrewPage", true)!;
            page = Activator.CreateInstance(type)!;
            request = Activator.CreateInstance(assembly.GetType("FlyBrainTrauma.InspectRequest", true)!)!;
            capture = type.GetMethod("Capture", BindingFlags.NonPublic | BindingFlags.Instance)!;
            packet = type.GetMethod("Packet", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var room = Hull.HullList.Where(h => h.Submarine == bots[0].Submarine && h.WaterPercentage < 5)
                .OrderByDescending(h => h.Rect.Width).First().WorldRect;
            origin = new Vector2(room.Center.X, room.Y - room.Height + 105f);
            Console.WriteLine($"HUD trial in room width {room.Width}");
        }

        if (tick % 3 == 0)
        {
            capture!.Invoke(page, [crew, request, (uint)tick]);
            for (int i = 0; i < bots.Length; i += 4)
            {
                var row = (INetSerializableStruct)packet!.Invoke(page, [i])!;
                var wire = new ReadWriteMessage();
                row.Write(wire);
                packets.Write(wire.LengthBits);
                packets.Write(wire.Buffer, 0, wire.LengthBytes);
            }
        }

        if (tick % 15 == 0)
        {
            var observer = bots[0];
            var other = threat ?? bots[1];
            bool visible = ISpatialEntity.IsCharacterVisible(other, observer, seeThroughWindows: false);
            bool friendly = HumanAIController.IsFriendly(observer, other);
            Console.WriteLine($"View {tick} {observer.WorldPosition} {other.WorldPosition} room {observer.CurrentHull?.ID}/{other.CurrentHull?.ID} team {observer.TeamID}/{other.TeamID} teamMate={friendly} visible={visible} enabled={observer.Enabled}/{other.Enabled} stun={observer.CharacterHealth.Stun} dead={other.IsDead} escorted={other.IsEscorted} invisible={other.InvisibleTimer}/{other.InDetectable}");
        }

        if (tick <= 300)
        {
            bots[0].TeleportTo(origin);
            int side = tick <= 200 ? 1 : -1;
            float separation = Math.Max(24f, 300f - (tick % 100) * 4.5f);
            var point = origin + new Vector2(side * separation, 0);
            if (tick <= 100)
            {
                bots[1].TeleportTo(point);
            }
            else
            {
                threat ??= Character.Create("husk".ToIdentifier(), point, "hudprobe");
                threat.KeepEnabledRegardlessOfDistanceFromPlayers = true;
                threat.TeleportTo(point);
            }
        }
    }

    public void Dispose() => packets.Dispose();
}
