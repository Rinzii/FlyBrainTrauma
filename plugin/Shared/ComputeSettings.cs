using System;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Networking;
using Barotrauma.Plugins;
using Microsoft.Xna.Framework;

namespace FlyBrainTrauma;

internal sealed partial class ComputeSetting : IntSetting
{
    private readonly (int Value, string Label)[] choices;

    internal Func<int, bool> Offers { get; set; } = _ => true;

    public ComputeSetting(string id, string label, int maximum, int initial = 0, params (int, string)[] choices)
        : base(id.ToIdentifier(), initial, label)
    {
        this.choices = choices;
        Range = new Point(0, maximum);
        ShowInUI = true;
        SyncMode = SettingSyncMode.ServerAuthority;
    }

    private bool Accepts(int value)
    {
        if (choices.Length == 0)
        {
            return value >= Range.X && value <= Range.Y;
        }

        foreach (var choice in choices)
        {
            if (choice.Value == value)
            {
                return true;
            }
        }

        return false;
    }

    public override void Load(XElement element)
    {
        base.Load(element);
        if (!Accepts(Value) || !Offers(Value))
        {
            ResetToDefault();
        }
    }

    public override void ReadMessage(IReadMessage readMessage)
    {
        int requested = readMessage.ReadInt32();
        if (Accepts(requested))
        {
            Value = requested;
        }
    }
}

internal sealed class ComputeSettings
{
    internal readonly ComputeSetting Supported = new("fbt.supported", "Supported backends", int.MaxValue) { ShowInUI = false };
    internal readonly ComputeSetting Backend = new("fbt.backend", "Simulation backend", 5, 0,
        (0, "Launch setting (default Auto)"), (1, "CPU"), (3, "Automatic (GPU, then CPU)"),
        (4, "Metal 4 (macOS)"), (2, "HIP (AMD)"), (5, "CUDA (NVIDIA)"));
    internal readonly ComputeSetting Workers = new("fbt.workers", "CPU workers (0 uses launch setting)", 512);
    internal readonly ComputeSetting Reserve = new("fbt.reserve", "Game headroom % (CPU and automatic GPU)", 75, 25);
    internal readonly ComputeSetting Threads = new("fbt.threads", "GPU threads per workgroup", 1024, 0,
        (0, "Launch setting (default 512)"), (128, "128"), (256, "256"), (512, "512"), (1024, "1024"));
    internal readonly ComputeSetting Possession = new("fbt.auto", "Fly brains take over crew bots automatically", 1, 1, (0, "Off"), (1, "On"));
    internal readonly ComputeSetting Pastimes = new("fbt.pastimes", "Off-duty flies choose their own pastimes", 1, 1, (0, "Off"), (1, "On"));

    private readonly ISettingsService service;

    internal ComputeSettings(ISettingsService service, SettingIsAllowedToSetDelegate canEdit, Action<string> warn)
    {
        this.service = service;
        foreach (var setting in new[] { Supported, Backend, Workers, Threads, Reserve, Possession, Pastimes })
        {
            setting.IsAllowedToSet = canEdit;
            service.RegisterSetting(setting);
        }

        Supported.IsAllowedToSet = (_, client) => client == null;
        Backend.Offers = backend => Backends.Offers(HostBackends, backend);

        try
        {
            service.Load();
        }
        catch (Exception exception)
        {
            warn($"FlyBrainTrauma could not load compute settings: {exception.Message}");
        }
    }

#if FBT_SOLO
    private uint HostBackends => GameMain.Client == null ? Backends.Supported : (uint)Supported.Value;
#else
    private static uint HostBackends => Backends.Supported;

    internal void Announce() => Supported.Set((int)Backends.Supported);
#endif

    internal BindingMode Binding => Possession.Value == 1 ? BindingMode.Crew : BindingMode.Off;
    internal bool Leisure => Pastimes.Value == 1;

    internal void Save() => service.Save();
}
