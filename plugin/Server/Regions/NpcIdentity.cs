using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Barotrauma;

namespace FlyBrainTrauma;

internal static class NpcIdentity
{
    private sealed record Resident(Location Location, int Identifier);
    private static readonly ConditionalWeakTable<AICharacter, Resident> residents = new();
    private static readonly Identifier OutpostNpc = "outpostnpc".ToIdentifier();

    public static bool Eligible(AICharacter bot) =>
        bot.TeamID == CharacterTeamType.FriendlyNPC && WorldBot.Available(bot);

    private static List<Character>? Roster(Submarine? station) =>
        station?.Info?.OutpostNPCs.TryGetValue(OutpostNpc, out var roster) == true ? roster : null;

    public static Submarine? Home(AICharacter bot)
    {
        if (Level.Loaded is { } level)
        {
            if (Roster(level.StartOutpost)?.Contains(bot) == true) { return level.StartOutpost; }

            if (Roster(level.EndOutpost)?.Contains(bot) == true) { return level.EndOutpost; }
        }

        return (bot.AIController as HumanAIController)?.ShipCommandManager?.CommandedSubmarine ?? bot.Submarine;
    }

    public static bool Traveling(AICharacter bot) =>
        bot.Submarine?.Info?.IsPlayer == true || Home(bot) != bot.Submarine;

    public static string Category(AICharacter bot)
    {
        if (Traveling(bot)) { return "traveler"; }

        if (bot.SpawnedByOutpostGenerator || bot.Submarine?.Info?.IsOutpost == true) { return "outpost"; }

        return bot.Submarine == null ? "other" : "submarine";
    }

    public static bool PermanentlyRemoved(AICharacter bot) =>
        bot.IsDead || bot.Info?.PermanentlyDead == true ||
        (bot.Removed && residents.TryGetValue(bot, out var resident) &&
            resident.Location.KilledCharacters.Any(killed => killed.Identifier == resident.Identifier));

    public static string? StableKey(AICharacter bot)
    {
        if (!bot.SpawnedByOutpostGenerator || bot.HumanPrefab is not { } prefab ||
            bot.Info is not { Head.Preset.TagSet: { Count: > 0 } tags } info ||
            string.IsNullOrWhiteSpace(info.OriginalName) || bot.JobIdentifier.IsEmpty ||
            prefab.Identifier.IsEmpty || prefab.NpcSetIdentifier.IsEmpty || Level.Loaded is not { } level ||
            GameMain.GameSession?.GameMode is not CampaignMode { Map: { } map } || string.IsNullOrWhiteSpace(map.Seed))
        {
            return null;
        }

        var start = Roster(level.StartOutpost);
        var end = Roster(level.EndOutpost);
        bool atStart = start?.Contains(bot) == true;
        bool atEnd = end?.Contains(bot) == true;
        if (atStart && atEnd)
        {
            throw new InvalidOperationException("Resident belongs to both station rosters.");
        }

        var location = atStart ? level.StartLocation : atEnd ? level.EndLocation : null;
        int index = location == null ? -1 : map.Locations.IndexOf(location);
        if (location == null || index < 0) { return null; }

        int id = info.GetIdentifierUsingOriginalName();
        foreach (var other in (atStart ? start : end)!)
        {
            if (other != bot && other.Info is { Head.Preset: not null } existing &&
                (existing.GetIdentifierUsingOriginalName() == id || existing.GetIdentifier() == id))
            {
                throw new InvalidOperationException($"Duplicate resident identifier {id} at station {index}.");
            }
        }

        if (location.KilledCharacters.Any(killed => killed.Identifier == id)) { return null; }

        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(map.Seed);
        writer.Write(index);
        writer.Write(id);
        writer.Write(prefab.NpcSetIdentifier.Value);
        writer.Write(prefab.Identifier.Value);
        writer.Write(bot.JobIdentifier.Value);
        writer.Write(info.OriginalName);
        writer.Write(tags.Count);

        foreach (var tag in tags.Select(tag => tag.Value).Order(StringComparer.Ordinal))
        {
            writer.Write(tag);
        }

        var head = info.Head;
        writer.Write(head.Preset.SheetIndex.X);
        writer.Write(head.Preset.SheetIndex.Y);
        writer.Write(head.HairIndex);
        writer.Write(head.BeardIndex);
        writer.Write(head.MoustacheIndex);
        writer.Write(head.FaceAttachmentIndex);
        writer.Write(head.SkinColor.PackedValue);
        writer.Write(head.HairColor.PackedValue);
        writer.Write(head.FacialHairColor.PackedValue);
        residents.AddOrUpdate(bot, new Resident(location, id));
        return "outpost:" + Convert.ToHexString(SHA256.HashData(stream.GetBuffer().AsSpan(0, (int)stream.Length)));
    }
}
