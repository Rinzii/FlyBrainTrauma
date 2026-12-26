using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
#if !FBT_SOLO
using Barotrauma.Networking;
#endif

namespace FlyBrainTrauma;

internal readonly record struct Ware(Character Merchant, Location.StoreInfo Store, ItemPrefab Item, int Price);

internal static class Market
{
    private const InvSlotType Hands = InvSlotType.LeftHand | InvSlotType.RightHand;
    private static readonly HashSet<Identifier> Carriers = typeof(Pickable).Assembly.GetTypes()
        .Where(static type => typeof(Pickable).IsAssignableFrom(type)).Select(static type => type.Name.ToIdentifier()).ToHashSet();
    private static readonly Dictionary<ItemPrefab, InvSlotType[]> Fits = new();

    public static List<Ware> Offers(AICharacter fly, Func<ItemPrefab, bool> allowed)
    {
        var wares = new List<Ware>();
        if (Purse(fly) == null || Cargo(fly) is not { } cargo)
        {
            return wares;
        }

        foreach (var merchant in Character.CharacterList)
        {
            if (Store(fly, merchant) is not { } store || wares.Any(ware => ware.Store == store))
            {
                continue;
            }

            foreach (var stock in store.Stock)
            {
                if (Price(fly, cargo, store, stock.ItemPrefab, allowed) is { } price)
                {
                    wares.Add(new Ware(merchant, store, stock.ItemPrefab, price));
                }
            }
        }

        return wares;
    }

    public static bool Buy(AICharacter fly, Ware ware)
    {
        if (Purse(fly) is not { } purse || ware.Price > purse || Cargo(fly) is not { } cargo || Store(fly, ware.Merchant) != ware.Store ||
            Price(fly, cargo, ware.Store, ware.Item, static _ => true) != ware.Price)
        {
            return false;
        }

        var item = new Item(ware.Item, fly.Position, fly.Submarine);
        if (item.GetComponent<Holdable>() is { Attached: true })
        {
            item.Drop(dropper: null, createNetworkEvent: false);
        }

        if (!Stash(fly, item))
        {
            item.Remove();
            return false;
        }

        fly.Wallet.Deduct(ware.Price);
        var bought = cargo.GetPurchasedItems(ware.Store, create: true);
        if (bought.Find(entry => entry.ItemPrefab == ware.Item && entry.DeliverImmediately) is { } entry)
        {
            entry.Quantity++;
            entry.Delivered = true;
        }
        else
        {
            bought.Add(new PurchasedItem(ware.Item, 1, fly.Info.GetIdentifier()) { DeliverImmediately = true, Delivered = true });
        }

        ware.Store.Balance += ware.Price;
        cargo.OnPurchasedItemsChanged.Invoke(cargo);
#if !FBT_SOLO
        Entity.Spawner?.CreateNetworkEvent(new EntitySpawner.SpawnEntity(item));
        GameServer.Log($"{GameServer.CharacterLogName(fly)} purchased {item.Name} for {TextManager.FormatCurrency(ware.Price)}", ServerLog.MessageType.Money);
#endif
        CargoManager.ItemSpawned(item);
        return true;
    }

    private static int? Purse(AICharacter fly) => fly.IsIncapacitated || fly.Removed || GameLink.Played(fly) ? null : fly.Wallet.Balance;

    private static CargoManager? Cargo(AICharacter fly)
    {
        if (GameMain.GameSession?.Campaign is not { } campaign || !Level.IsLoadedFriendlyOutpost || Level.Loaded.StartOutpost is not { } outpost)
        {
            return null;
        }

        return fly.Submarine == outpost || Submarine.MainSub?.DockedTo.Contains(outpost) == true ? campaign.CargoManager : null;
    }

    private static Location.StoreInfo? Store(AICharacter fly, Character merchant)
    {
        if (merchant.CampaignInteractionType != CampaignMode.InteractionType.Store || merchant.Removed || merchant.IsDead || merchant.IsIncapacitated ||
            merchant.IsHostileToPlayerTeam || !HumanAIController.IsFriendly(merchant, fly))
        {
            return null;
        }

        return GameMain.GameSession?.Campaign?.Map?.CurrentLocation?.GetStore(merchant.MerchantIdentifier);
    }

    private static int? Price(AICharacter fly, CargoManager cargo, Location.StoreInfo store, ItemPrefab item, Func<ItemPrefab, bool> allowed)
    {
        if (!allowed(item))
        {
            return null;
        }

        int shelf = store.Stock.Find(stock => stock.ItemPrefab == item)?.Quantity ?? 0;
        int left = shelf - cargo.GetPurchasedItemCount(store, item) - (cargo.GetBuyCrateItem(store, item)?.Quantity ?? 0);
        if (left <= 0 || !item.CanBeBoughtFrom(store, out var price) || item.DefaultPrice is not { } listed ||
            listed.RequiresUnlock && !fly.HasStoreAccessForItem(item) || !Trusted(store, price) || !Room(fly, item))
        {
            return null;
        }

        return store.GetAdjustedItemBuyPrice(item, price);
    }

    private static bool Trusted(Location.StoreInfo store, PriceInfo price)
    {
        if (price.MinReputation.Count == 0)
        {
            return true;
        }

        var faction = store.GetMerchantOrLocationFactionIdentifier();
        if (!price.MinReputation.ContainsKey(faction))
        {
            var home = store.Location;
            faction = price.MinReputation.Keys.FirstOrDefault(key => key == home.Faction?.Prefab.Identifier || key == home.SecondaryFaction?.Prefab.Identifier, faction);
        }

        return GameMain.GameSession?.Campaign is { } campaign && price.MinReputation.TryGetValue(faction, out float least) &&
            MathF.Round(campaign.GetReputation(faction)) >= least;
    }

    private static bool Room(AICharacter fly, ItemPrefab item) =>
        Slots(item).Any(slot => slot == InvSlotType.Any ? Spare(fly, item) : Freeable(fly, slot));

    private static bool Spare(AICharacter fly, ItemPrefab item)
    {
        var bag = fly.Inventory;
        for (int i = 0; i < bag.Capacity; i++)
        {
            if (bag.SlotTypes[i] == InvSlotType.Any && bag.CanBePutInSlot(item, i, item.Health, 0))
            {
                return true;
            }
        }

        return bag.AllItems.Any(held => Pocket(held) is { } pocket && pocket.CanProbablyBePut(item, item.Health, 0));
    }

    private static bool Freeable(AICharacter fly, InvSlotType slot)
    {
        if (slot == InvSlotType.None || (slot & ~Hands) != 0 ||
            slot.HasFlag(InvSlotType.RightHand) && fly.AnimController.GetLimb(LimbType.RightHand) == null ||
            slot.HasFlag(InvSlotType.LeftHand) && fly.AnimController.GetLimb(LimbType.LeftHand) == null)
        {
            return false;
        }

        var bag = fly.Inventory;
        var held = new List<Item>();
        int free = 0;
        for (int i = 0; i < bag.Capacity; i++)
        {
            var inside = bag.GetItemAt(i);
            if (bag.SlotTypes[i] == InvSlotType.Any && inside == null)
            {
                ++free;
            }
            else if (inside != null && slot.HasFlag(bag.SlotTypes[i]) && !held.Contains(inside))
            {
                held.Add(inside);
            }
        }

        return held.Count <= free && held.All(static each => !each.IsStuckInHandSlot && each.AllowedSlots.Contains(InvSlotType.Any));
    }

    private static bool Stash(AICharacter fly, Item item)
    {
        var bag = fly.Inventory;
        foreach (var slot in item.AllowedSlots)
        {
            if (slot == InvSlotType.Any)
            {
                if (bag.TryPutItem(item, user: null, [InvSlotType.Any]) ||
                    bag.AllItems.ToList().Any(held => Pocket(held) is { } pocket && pocket.TryPutItem(item, user: null, item.AllowedSlots)))
                {
                    return true;
                }
            }
            else if (Freeable(fly, slot) && bag.TryPutItem(item, user: null, [slot]))
            {
                return true;
            }
        }

        return false;
    }

    private static ItemInventory? Pocket(Item held) =>
        held.OwnInventory is { Container: { DrawInventory: true } box } pocket && box.IsAccessible() ? pocket : null;

    private static InvSlotType[] Slots(ItemPrefab item)
    {
        if (Fits.TryGetValue(item, out var known))
        {
            return known;
        }

        var slots = new List<InvSlotType>();
        foreach (var part in item.ConfigElement.Elements())
        {
            var kind = part.NameAsIdentifier();
            if (!Carriers.Contains(kind))
            {
                continue;
            }

            foreach (string combination in part.GetAttributeString("slots", kind == nameof(Planter) ? "None" : "Any").Split(','))
            {
                var slot = InvSlotType.None;
                foreach (string name in combination.Split('+'))
                {
                    slot |= name.Trim().Equals("bothhands", StringComparison.OrdinalIgnoreCase) ? Hands
                        : Enum.TryParse(name.Trim(), out InvSlotType single) ? single : InvSlotType.None;
                }

                slots.Add(slot);
            }
        }

        return Fits[item] = slots.ToArray();
    }
}
