using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Hope = (string Item, string Seller, int Price, int Times, bool Wished);

namespace FlyBrainTrauma;

public enum BindingMode { Off, Crew, World }

public sealed class BrainRoster
{
    private const string Key = "FlyBrainTrauma.Roster.1";
    private const int Format = 1;
    private readonly ConditionalWeakTable<object, StrongBox<(Guid Id, bool Bound, bool Frozen)>> identities;
    private readonly ConditionalWeakTable<object, StrongBox<bool>> world;
    private readonly ConditionalWeakTable<object, StrongBox<bool>> expected;
    private readonly ConditionalWeakTable<object, StrongBox<bool>> blocked;
    private readonly ConditionalWeakTable<object, StrongBox<int>> money;
    private readonly ConditionalWeakTable<object, StrongBox<Hope[]>> hopes;
    private readonly ConditionalWeakTable<object, StrongBox<(string Kind, string About, int Reached, int Goal)?>> aims;
    private readonly ConditionalWeakTable<object, StrongBox<Guid>> servers;
    private readonly Dictionary<BrainIdentity, string> regional = new();
    private readonly HashSet<BrainIdentity> returning = new();
    private readonly HashSet<(Guid Campaign, Guid Character)> crew = new();

    public BrainRoster()
    {
        identities = Shared<StrongBox<(Guid, bool, bool)>>(Key);
        world = Shared<StrongBox<bool>>(Key + ".World");
        expected = Shared<StrongBox<bool>>(Key + ".Expected");
        blocked = Shared<StrongBox<bool>>(Key + ".Blocked");
        money = Shared<StrongBox<int>>(Key + ".Money");
        hopes = Shared<StrongBox<Hope[]>>(Key + ".Hopes");
        aims = Shared<StrongBox<(string, string, int, int)?>>(Key + ".Aims");
        servers = Shared<StrongBox<Guid>>(Key + ".Server");
    }

    private static ConditionalWeakTable<object, T> Shared<T>(string key) where T : class
    {
        var domain = AppDomain.CurrentDomain;
        lock (domain)
        {
            var table = domain.GetData(key) as ConditionalWeakTable<object, T> ?? new();
            domain.SetData(key, table);

            return table;
        }
    }

    private StrongBox<(Guid Id, bool Bound, bool Frozen)> Entry(object owner)
        => identities.GetValue(owner, static _ => new((Guid.NewGuid(), false, false)));

    private Guid Home(object campaign, string server)
        => servers.GetValue(campaign, _ => new(new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(server)).AsSpan(0, 16)))).Value;

    public BrainIdentity Identify(string server, object campaign, object info)
    {
        CheckCampaign(campaign);

        return new BrainIdentity(Home(campaign, server), Entry(campaign).Value.Id, Entry(info).Value.Id);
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
        var id = RegionalId(Home(campaign, server), Entry(campaign).Value.Id, key);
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
    public bool Released(object owner) => Expected(owner) && !Bound(owner);
    public void Bind(object owner, bool bound)
    {
        Entry(owner).Value.Bound = bound;
        if (bound)
        {
            expected.GetOrCreateValue(owner).Value = true;
        }
    }

    public int? Money(object owner) => money.TryGetValue(owner, out var balance) ? balance.Value : null;
    public Hope[] Hopes(object owner) => hopes.TryGetValue(owner, out var known) ? known.Value! : [];
    public void Remember(object owner, Hope[] known) => hopes.GetValue(owner, static _ => new([])).Value = known;
    public Aspiration? Aim(object owner) => aims.TryGetValue(owner, out var held) && held.Value is { } aim ? new Aspiration(aim.Kind, aim.About, aim.Reached, aim.Goal) : null;
    public void Aspire(object owner, Aspiration? aim) => aims.GetOrCreateValue(owner).Value = aim is { } held ? (held.Kind, held.About, held.Reached, held.Goal) : null;
    public void Keep(object owner, int? balance)
    {
        if (balance is { } amount)
        {
            money.GetOrCreateValue(owner).Value = amount;
        }
        else
        {
            money.Remove(owner);
        }
    }

    public Func<BindingMode> Fallback { get; init; } = static () => BindingMode.Crew;

    public BindingMode Automatic(object campaign) => !world.TryGetValue(campaign, out var active) ? Fallback() :
        !Bound(campaign) ? BindingMode.Off : active.Value ? BindingMode.World : BindingMode.Crew;

    public void SetAutomatic(object campaign, BindingMode? choice)
    {
        Entry(campaign).Value.Bound = choice is BindingMode.Crew or BindingMode.World;
        if (choice is { } mode)
        {
            world.GetOrCreateValue(campaign).Value = mode == BindingMode.World;
        }
        else
        {
            world.Remove(campaign);
        }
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

    private static Hope[] Hoped(XElement row) => FlyBrainTrauma.Hopes.Restore(row.Elements("flybrainhope").Select(static hope => ((string?)hope.Attribute("item") ?? "",
        (string?)hope.Attribute("seller") ?? "", (int?)hope.Attribute("price") ?? 0, (int?)hope.Attribute("times") ?? 1, (bool?)hope.Attribute("wished") ?? false)));

    private static Aspiration? Aimed(XElement row) => row.Element("flybrainaspiration") is { } saved && (string?)saved.Attribute("about") is { Length: > 0 } about &&
        new Aspiration((string?)saved.Attribute("kind") ?? "", about, (int?)saved.Attribute("reached") ?? 0, (int?)saved.Attribute("goal") ?? 0) is
            { Reachable: true } aim ? aim : null;

    private static XElement? Members(XElement root, string name)
        => root.Elements().FirstOrDefault(e => e.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase));

    private void ApplyCampaign(object campaign, XElement root, IEnumerable<(object Info, string Original, bool Reserve)> roster, bool loading)
    {
        var rows = (Members(root, "bots") ?? Members(root, "crew"))?.Elements()
            .Where(e => e.Name.LocalName.Equals("Character", StringComparison.OrdinalIgnoreCase)).ToArray() ?? Array.Empty<XElement>();
        var actors = roster.ToArray();
        var seen = new HashSet<Guid>();
        var assignments = new List<(object Owner, XElement Row, Guid Id, bool Bound, bool Expected, int? Money, Hope[] Hopes, Aspiration? Aim)>();
        bool identified = root.Attribute("flybraincampaign") != null;
        int format = (int?)root.Attribute("flybrainformat") ?? 0;
        if (loading && format > Format)
        {
            throw new NotSupportedException("A newer version of FlyBrainTrauma saved this campaign");
        }

        bool hasSaves = loading && format != 0;
        if (hasSaves && !identified)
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
                string original = (string?)row.Attribute("originalname") is { Length: > 0 } born ? born : (string?)row.Attribute("name") ?? "";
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
                bool required = hasSaves && ((bool?)row.Attribute("flybrainexpected") ?? false);
                int? balance = loading ? (int?)row.Attribute("flybrainmoney") : Money(current[i].Info);
                assignments.Add((current[i].Info, row, identity, bound, required, balance, loading ? Hoped(row) : Hopes(current[i].Info),
                    loading ? Aimed(row) : Aim(current[i].Info)));
            }
        }

        var scope = Entry(campaign).Value;
        Guid home = Guid.Empty;
        if (loading)
        {
            if (root.Attribute("flybrainserver") is { } savedServer && (!Guid.TryParse(savedServer.Value, out home) || home == Guid.Empty))
            {
                throw new InvalidDataException("Invalid fly brain server identity");
            }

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

            Entry(campaign).Value = scope;
            SetAutomatic(campaign, root.Attribute("flybrainauto") == null ? null : !scope.Bound ? BindingMode.Off :
                (bool?)root.Attribute("flybrainworld") == true ? BindingMode.World : BindingMode.Crew);
            servers.Remove(campaign);
            if (home != Guid.Empty)
            {
                servers.Add(campaign, new(home));
            }

            foreach (var id in regional.Keys.Where(id => id.Campaign == campaignId).ToArray())
            {
                Forget(id);
            }
            foreach (var (id, key) in restored)
            {
                regional.Add(id, key);
                if (hasSaves)
                {
                    Expect(id);
                }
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
            root.SetAttributeValue("flybrainformat", Format);
            root.SetAttributeValue("flybraincampaign", scope.Id.ToString("N"));
            root.SetAttributeValue("flybrainserver", servers.TryGetValue(campaign, out var known) ? known.Value.ToString("N") : null);
            root.SetAttributeValue("flybrainauto", world.TryGetValue(campaign, out _) ? scope.Bound : null);
            root.SetAttributeValue("flybrainworld", Automatic(campaign) == BindingMode.World ? true : null);
            root.SetAttributeValue("flybrainfrozen", scope.Frozen);
            root.Elements("flybrainregions").Remove();
            if (residents.HasElements)
            {
                root.Add(residents);
            }
        }

        crew.RemoveWhere(item => item.Campaign == campaignId);
        foreach (var (owner, row, id, bound, required, balance, known, aspiration) in assignments)
        {
            crew.Add((campaignId, id));
            if (loading)
            {
                Entry(owner).Value = (id, bound, false);
                expected.GetOrCreateValue(owner).Value = required;
                Keep(owner, balance);
                Remember(owner, known);
                Aspire(owner, aspiration);
            }
            else
            {
                row.SetAttributeValue("flybrainid", id.ToString("N"));
                row.SetAttributeValue("flybrainbound", Bound(owner));
                row.SetAttributeValue("flybrainexpected", Expected(owner));
                row.SetAttributeValue("flybrainmoney", balance);
                row.Elements("flybrainaspiration").Remove();
                if (aspiration is { } aim)
                {
                    row.Add(new XElement("flybrainaspiration", new XAttribute("kind", aim.Kind), new XAttribute("about", aim.About),
                        new XAttribute("reached", aim.Reached), new XAttribute("goal", aim.Goal)));
                }

                row.Elements("flybrainhope").Remove();
                row.Add(known.Select(static hope => new XElement("flybrainhope", new XAttribute("item", hope.Item), new XAttribute("seller", hope.Seller),
                    new XAttribute("price", hope.Price), new XAttribute("times", hope.Times), new XAttribute("wished", hope.Wished))));
            }
        }
    }
}
