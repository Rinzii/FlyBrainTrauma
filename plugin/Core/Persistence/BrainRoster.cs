using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace FlyBrainTrauma;

public enum BindingMode { Off, Crew, World }

public sealed class BrainRoster
{
    private const string Key = "FlyBrainTrauma.Roster.1";
    private readonly ConditionalWeakTable<object, StrongBox<(Guid Id, bool Bound, bool Frozen)>> identities;
    private readonly ConditionalWeakTable<object, StrongBox<bool>> world;
    private readonly ConditionalWeakTable<object, StrongBox<bool>> expected;
    private readonly ConditionalWeakTable<object, StrongBox<bool>> blocked;
    private readonly Dictionary<BrainIdentity, string> regional = new();
    private readonly HashSet<BrainIdentity> returning = new();
    private readonly HashSet<(Guid Campaign, Guid Character)> crew = new();

    public BrainRoster()
    {
        var domain = AppDomain.CurrentDomain;
        identities = domain.GetData(Key) as ConditionalWeakTable<object, StrongBox<(Guid, bool, bool)>> ?? new();
        domain.SetData(Key, identities);
        world = domain.GetData(Key + ".World") as ConditionalWeakTable<object, StrongBox<bool>> ?? new();
        domain.SetData(Key + ".World", world);
        expected = domain.GetData(Key + ".Expected") as ConditionalWeakTable<object, StrongBox<bool>> ?? new();
        domain.SetData(Key + ".Expected", expected);
        blocked = domain.GetData(Key + ".Blocked") as ConditionalWeakTable<object, StrongBox<bool>> ?? new();
        domain.SetData(Key + ".Blocked", blocked);
    }

    private StrongBox<(Guid Id, bool Bound, bool Frozen)> Entry(object owner)
        => identities.GetValue(owner, static _ => new((Guid.NewGuid(), false, false)));

    public BrainIdentity Identify(string server, object campaign, object info)
    {
        CheckCampaign(campaign);
        Guid installation = new(SHA256.HashData(Encoding.UTF8.GetBytes(server)).AsSpan(0, 16));

        return new BrainIdentity(installation, Entry(campaign).Value.Id, Entry(info).Value.Id);
    }

    private static BrainIdentity RegionalId(Guid server, Guid campaign, string key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 256 || key.Any(char.IsControl) || key != key.Trim())
        {
            throw new InvalidDataException("Invalid regional identity key");
        }

        var identity = new BrainIdentity(server, campaign, Guid.Empty);
        Span<byte> bytes = stackalloc byte[48];
        identity.Write(bytes);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("FBT-REGION-1"u8);
        hash.AppendData(bytes[..32]);
        hash.AppendData(new UTF8Encoding(false, true).GetBytes(key));
        return identity with { Character = new Guid(hash.GetHashAndReset().AsSpan(0, 16)) };
    }

    public BrainIdentity Regional(string server, object campaign, string key)
    {
        CheckCampaign(campaign);
        Guid installation = new(SHA256.HashData(Encoding.UTF8.GetBytes(server)).AsSpan(0, 16));
        var id = RegionalId(installation, Entry(campaign).Value.Id, key);
        if (crew.Contains((id.Campaign, id.Character)) || regional.TryGetValue(id, out string? existing) && existing != key)
        {
            throw new InvalidDataException("Ambiguous regional identity");
        }

        regional[id] = key;
        return id;
    }

    public bool Expected(BrainIdentity id) => returning.Contains(id);
    public void Expect(BrainIdentity id) => returning.Add(id);

    public void Forget(BrainIdentity id)
    {
        regional.Remove(id);
        returning.Remove(id);
    }

    public bool Bound(object owner) => identities.TryGetValue(owner, out var entry) && entry.Value.Bound;
    public bool Expected(object owner) => expected.TryGetValue(owner, out var entry) && entry.Value;
    public void Bind(object owner, bool bound)
    {
        Entry(owner).Value.Bound = bound;
        if (bound)
        {
            expected.GetOrCreateValue(owner).Value = true;
        }
    }
    public BindingMode Automatic(object campaign) => !Bound(campaign) ? BindingMode.Off :
        world.TryGetValue(campaign, out var active) && active.Value ? BindingMode.World : BindingMode.Crew;

    public void SetAutomatic(object campaign, BindingMode mode)
    {
        Entry(campaign).Value.Bound = mode != BindingMode.Off;
        world.GetOrCreateValue(campaign).Value = mode == BindingMode.World;
    }

    public bool Learning(object campaign) => !Entry(campaign).Value.Frozen;
    public void Learn(object campaign, bool learning) => Entry(campaign).Value.Frozen = !learning;

    public bool Blocked(object? campaign) => campaign != null && blocked.TryGetValue(campaign, out _);

    private void CheckCampaign(object campaign)
    {
        if (Blocked(campaign))
        {
            throw new InvalidDataException("Reload a campaign with a valid fly brain roster before binding or saving brains");
        }
    }

    public void Campaign(object campaign, XElement root, IEnumerable<(object Info, string Original, bool Reserve)> roster, bool loading)
    {
        try
        {
            if (!loading)
            {
                CheckCampaign(campaign);
            }
            else if (root.Attribute("flybraininvalid") != null)
            {
                throw new InvalidDataException("The fly brain roster could not be verified when this campaign was saved");
            }

            ApplyCampaign(campaign, root, roster, loading);
            blocked.Remove(campaign);
        }
        catch
        {
            if (loading)
            {
                blocked.GetOrCreateValue(campaign).Value = true;
            }
            else if (root.Attribute("flybraincampaign") == null)
            {
                root.SetAttributeValue("flybraininvalid", true);
            }

            throw;
        }
    }

    private void ApplyCampaign(object campaign, XElement root, IEnumerable<(object Info, string Original, bool Reserve)> roster, bool loading)
    {
        var rows = root.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("bots", StringComparison.OrdinalIgnoreCase))?.Elements()
            .Where(e => e.Name.LocalName.Equals("Character", StringComparison.OrdinalIgnoreCase)).ToArray() ?? Array.Empty<XElement>();
        var actors = roster.ToArray();
        var seen = new HashSet<Guid>();
        var assignments = new List<(object Owner, XElement Row, Guid Id, bool Bound, bool Expected)>();
        bool identified = root.Attribute("flybraincampaign") != null;
        if (loading && !identified && (root.Element("flybrainregions") != null || root.Attribute("flybrainauto") != null ||
            root.Attribute("flybrainfrozen") != null || rows.Any(row => row.Attribute("flybrainid") != null ||
                row.Attribute("flybrainbound") != null || row.Attribute("flybrainexpected") != null)))
        {
            throw new InvalidDataException("Missing fly brain campaign identity");
        }

        foreach (bool reserve in new[] { false, true })
        {
            var saved = rows.Where(row => ((bool?)row.Attribute("IsOnReserveBench") ?? false) == reserve).ToArray();
            var current = actors.Where(a => a.Reserve == reserve).ToArray();
            if (saved.Length != current.Length)
            {
                throw new InvalidDataException("Saved bot roster does not match the active and reserve lists");
            }

            for (int i = 0; i < saved.Length; ++i)
            {
                var row = saved[i];
                string original = (string?)row.Attribute("originalname") ?? (string?)row.Attribute("name") ?? "";
                if (original != current[i].Original)
                {
                    throw new InvalidDataException("Bot identity did not match its campaign record");
                }

                Guid identity = Entry(current[i].Info).Value.Id;
                if (loading && identified && !Guid.TryParse((string?)row.Attribute("flybrainid"), out identity))
                {
                    throw new InvalidDataException("Invalid fly brain identity in campaign");
                }
                if (identity == Guid.Empty || !seen.Add(identity))
                {
                    throw new InvalidDataException("Ambiguous fly brain identity in campaign");
                }

                bool bound = loading && ((bool?)row.Attribute("flybrainbound") ?? false);
                bool required = loading && ((bool?)row.Attribute("flybrainexpected") ?? bound);
                assignments.Add((current[i].Info, row, identity, bound, required));
            }
        }

        var scope = Entry(campaign).Value;
        if (loading)
        {
            if (root.Attribute("flybraincampaign") is { } savedScope)
            {
                if (!Guid.TryParse(savedScope.Value, out Guid scopeId) || scopeId == Guid.Empty)
                {
                    throw new InvalidDataException("Invalid fly brain campaign identity");
                }

                scope.Id = scopeId;
            }

            scope.Bound = (bool?)root.Attribute("flybrainauto") ?? false;
            scope.Frozen = (bool?)root.Attribute("flybrainfrozen") ?? false;
        }

        Guid campaignId = scope.Id;
        if (loading)
        {
            var restored = new Dictionary<BrainIdentity, string>();
            foreach (var row in root.Elements("flybrainregions").Elements("brain"))
            {
                string key = (string?)row.Attribute("key") ?? "";
                if (!Guid.TryParse((string?)row.Attribute("server"), out Guid server) || server == Guid.Empty)
                {
                    throw new InvalidDataException("Missing regional server identity");
                }

                var id = RegionalId(server, campaignId, key);
                if ((string?)row.Attribute("id") != id.Character.ToString("N") || (ulong?)row.Attribute("seed") != id.Seed ||
                    !seen.Add(id.Character) || !restored.TryAdd(id, key))
                {
                    throw new InvalidDataException("Invalid or duplicate regional identity");
                }
            }

            world.GetOrCreateValue(campaign).Value = (bool?)root.Attribute("flybrainworld") ?? false;
            Entry(campaign).Value = scope;
            foreach (var id in regional.Keys.Where(id => id.Campaign == campaignId).ToArray())
            {
                Forget(id);
            }
            foreach (var (id, key) in restored)
            {
                regional.Add(id, key);
                Expect(id);
            }
        }
        else
        {
            var residents = new XElement("flybrainregions");
            foreach (var (id, key) in regional)
            {
                if (id.Campaign != campaignId || !Expected(id))
                {
                    continue;
                }
                if (!seen.Add(id.Character))
                {
                    throw new InvalidDataException("Duplicate regional identity");
                }
                residents.Add(new XElement("brain", new XAttribute("server", id.Server.ToString("N")),
                    new XAttribute("key", key), new XAttribute("id", id.Character.ToString("N")), new XAttribute("seed", id.Seed)));
            }

            root.SetAttributeValue("flybraininvalid", null);
            root.SetAttributeValue("flybraincampaign", scope.Id.ToString("N"));
            root.SetAttributeValue("flybrainauto", scope.Bound);
            root.SetAttributeValue("flybrainworld", Automatic(campaign) == BindingMode.World ? true : null);
            root.SetAttributeValue("flybrainfrozen", scope.Frozen);
            root.Elements("flybrainregions").Remove();
            if (residents.HasElements)
            {
                root.Add(residents);
            }
        }

        crew.RemoveWhere(item => item.Campaign == campaignId);
        foreach (var (owner, row, id, bound, required) in assignments)
        {
            crew.Add((campaignId, id));
            if (loading)
            {
                Entry(owner).Value = (id, bound, false);
                expected.GetOrCreateValue(owner).Value = required;
            }
            else
            {
                row.SetAttributeValue("flybrainid", id.ToString("N"));
                row.SetAttributeValue("flybrainbound", Bound(owner));
                row.SetAttributeValue("flybrainexpected", Expected(owner));
            }
        }
    }
}
