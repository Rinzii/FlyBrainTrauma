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
        if (!Accepts(Value))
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
    internal readonly ComputeSetting Backend = new("fbt.backend", "Simulation backend", 4, 0,
        (0, "Launch setting (default Auto)"), (1, "CPU"), (3, "Automatic (GPU, then CPU)"),
        (4, "Metal 4 (macOS)"), (2, "HIP (AMD)"));
    internal readonly ComputeSetting Workers = new("fbt.workers", "CPU workers (0 uses launch setting)", 512);
    internal readonly ComputeSetting Reserve = new("fbt.reserve", "Game headroom % (CPU and automatic GPU)", 75, 25);
    internal readonly ComputeSetting Threads = new("fbt.threads", "GPU threads per workgroup", 1024, 0,
        (0, "Launch setting (default 512)"), (128, "128"), (256, "256"), (512, "512"), (1024, "1024"));

    private readonly ISettingsService service;

    internal ComputeSettings(ISettingsService service, SettingIsAllowedToSetDelegate canEdit, Action<string> warn)
    {
        this.service = service;
        foreach (var setting in new[] { Backend, Workers, Threads, Reserve })
        {
            setting.IsAllowedToSet = canEdit;
            service.RegisterSetting(setting);
        }

        try
        {
            service.Load();
        }
        catch (Exception exception)
        {
            warn($"FlyBrainTrauma could not load compute settings: {exception.Message}");
        }
    }

    internal void Save() => service.Save();
}
