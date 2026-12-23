using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FlyBrainTrauma;

public sealed record RegionalSettings
{
    private const int HostSlotMiB = 32;
    private const ulong DeviceSlotBytes = 16UL << 20;
    public bool Enabled { get; init; }
    public string[] Categories { get; init; } = ["outpost", "submarine", "traveler", "other"];
    public float RadiusMeters { get; init; } = 50f;
    public float HysteresisMeters { get; init; } = 10f;
    public float PrefetchMeters { get; init; } = 30f;
    public float GraceSeconds { get; init; } = 10f;
    public float SuspendSeconds { get; init; } = 30f;
    public int MaxActive { get; init; } = 4;
    public int MaxSuspended { get; init; } = 4;
    public int MaxPending { get; init; } = 2;
    public int AdmissionsPerTick { get; init; } = 2;
    public int HostMiB { get; init; } = 512;
    public int GpuMiB { get; init; } = 1024;

    public static RegionalSettings Parse(string json)
    {
        var config = JsonSerializer.Deserialize<RegionalSettings>(json, new JsonSerializerOptions
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        });
        if (config == null || config.Categories == null ||
            Array.Exists(config.Categories, category => category is not ("outpost" or "submarine" or "traveler" or "other")))
        {
            throw new InvalidDataException("Invalid regional NPC categories");
        }

        if (config.RadiusMeters is <= 0 or > 100000 || config.HysteresisMeters is < 0 or > 100000 ||
            config.PrefetchMeters is < 0 or > 100000 || config.GraceSeconds is < 0 or > 86400 ||
            config.SuspendSeconds is < 0 or > 86400)
        {
            throw new InvalidDataException("Invalid regional activation distance or duration");
        }

        if (config.MaxActive is < 0 or > BrainBatch.MaxBrains || config.MaxSuspended is < 0 or > BrainBatch.MaxBrains ||
            config.MaxPending is < 1 or > BrainBatch.MaxBrains || config.AdmissionsPerTick is < 1 or > 2 ||
            config.HostMiB < 0 || config.GpuMiB < 0)
        {
            throw new InvalidDataException("Invalid regional population or memory budget");
        }

        return config;
    }

    public bool Includes(string category) => Array.IndexOf(Categories, category) >= 0;

    public bool WithinPrefetch(float meters) => meters <= RadiusMeters + PrefetchMeters;

    public int Capacity(int crew, in DeviceReading device)
    {
        int limit = Math.Min(MaxActive, Math.Min(BrainBatch.MaxBrains - crew, HostMiB / HostSlotMiB));
        if (device.UsesGpu)
        {
            ulong budget = (ulong)GpuMiB << 20;
            if (budget == 0 || budget < device.AllocatedBytes)
            {
                return 0;
            }

            ulong room = budget - device.AllocatedBytes;
            if (device.TotalBytes != 0)
            {
                room = Math.Min(room, device.FreeBytes);
            }

            limit = Math.Min(limit, (int)Math.Min((ulong)BrainBatch.MaxBrains, device.Batch + room / DeviceSlotBytes) - crew);
        }

        return Math.Max(0, limit);
    }

    public int SuspensionCapacity(int active) => Math.Clamp(HostMiB / HostSlotMiB - active, 0, MaxSuspended);
    public bool CanStage(int active, int suspended) => active + suspended < HostMiB / HostSlotMiB;
}

public struct RegionalWindow
{
    private double activeUntil;
    private double suspendUntil;

    public bool Active { get; private set; }
    public bool Warm { get; private set; }

    public void Update(RegionalSettings config, double now, float meters, bool relevant, bool bound)
    {
        if (relevant || meters <= config.RadiusMeters + (bound ? config.HysteresisMeters : 0f))
        {
            activeUntil = now + config.GraceSeconds;
            Active = true;
        }
        else
        {
            Active = bound && now < activeUntil;
        }

        if (!Active && bound)
        {
            suspendUntil = now + config.SuspendSeconds;
        }

        if (Active || config.WithinPrefetch(meters))
        {
            suspendUntil = now + config.SuspendSeconds;
            Warm = true;
        }
        else
        {
            Warm = now < suspendUntil;
        }
    }
}

public readonly record struct RegionalCounts(int Active, int Suspended, int Archived, int Loading, int Failed, int Total);
