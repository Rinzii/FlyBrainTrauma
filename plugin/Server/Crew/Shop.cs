using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Barotrauma;
using Hope = (string Item, string Seller, int Price, int Times, bool Wished);

namespace FlyBrainTrauma;

internal static class Shop
{
    private const int Choices = 3;
    private const double AgainSeconds = 60;
    private const double ShelfSeconds = 3;
    private static readonly ConditionalWeakTable<Character, StrongBox<(double At, List<Ware> Wares)>> shelves = new();
    private static readonly ConditionalWeakTable<Character, Dictionary<string, double>> seen = new();

    private sealed class Errand(Character bot, AIObjectiveManager manager, Deed deed, Ware ware) : Leisure(bot, manager)
    {
        public override Savor Savor => done ? new Savor(Vivid: deed == Deed.Buy ? 1f : 0.5f) : default;

        protected override void Act(float deltaTime)
        {
            SteeringManager.Reset();
            var fly = (AICharacter)character;
            string item = ware.Item.Identifier.Value;
            if (deed == Deed.Want)
            {
                FlyWallets.Remember(fly, Hopes.Wish(Hopes.Note(FlyWallets.Hopes(fly), item, Seller(ware), ware.Price, again: false), item));
                Pastimes.Say(fly, $"I want that {ware.Item.Name}. I have {Money(fly.Wallet.Balance)} of {Money(ware.Price)}.", "flybrainwish");
                done = true;
                return;
            }

            done = Market.Buy(fly, ware);
            Abandon = !done;
            if (!done)
            {
                return;
            }

            FlyWallets.Keep(fly);
            FlyWallets.Remember(fly, Hopes.Drop(FlyWallets.Hopes(fly), item));
            Pastimes.Say(fly, $"Bought {ware.Item.Name} for {Money(ware.Price)}. My own money.", "flybrainpurchase");
            foreach (var peer in FlyWallets.Flies.Where(peer => peer != fly && peer.CanHearCharacter(fly)))
            {
                Hear(peer, (item, Seller(ware), ware.Price, 1, false));
            }
        }
    }

    public static bool Wanted(Character bot, ItemPrefab item) => Trade.Worth(bot, item) > 0f && Trade.Need(bot, item) > 0f;

    public static void Offer(AICharacter bot, FlyCrewController crew, List<CrewGoal> goals)
    {
        if (!crew.Ashore)
        {
            return;
        }

        var before = FlyWallets.Hopes(bot);
        var known = before;
        if (!Character.CharacterList.Any(other => other.CampaignInteractionType == CampaignMode.InteractionType.Store &&
            (CrewScene.Visible(bot, other) || Hopes.Wished(known)?.Seller == other.MerchantIdentifier.Value)))
        {
            return;
        }

        if (Hopes.Wished(known) is { } old && !(ItemPrefab.Prefabs.TryGet(old.Item.ToIdentifier(), out var hoped) && Wanted(bot, hoped)))
        {
            known = Hopes.Drop(known, old.Item);
        }

        var wish = Hopes.Wished(known);
        int purse = bot.Wallet.Balance;
        bool earns = purse > 0 || bot.Wallet.RewardDistribution > 0;
        var choices = new List<CrewGoal>();
        foreach (var ware in Shelves(bot))
        {
            string item = ware.Item.Identifier.Value;
            bool wished = wish?.Item == item;
            bool affordable = ware.Price <= purse;
            bool visible = CrewScene.Visible(bot, ware.Merchant);
            if (!visible && !(wished && affordable && wish?.Seller == Seller(ware)))
            {
                continue;
            }

            if (!affordable)
            {
                known = Sight(bot, known, ware);
            }

            float pull = wished ? Thrift.Fulfill(ware.Price, purse) :
                affordable ? Thrift.Buy(ware.Price, purse, wish?.Price ?? 0) :
                earns ? Thrift.Want(ware.Price, purse, Hopes.Find(known, item)?.Times ?? 0, wish != null) : 0f;
            pull *= Trade.Worth(bot, ware.Item) * Trade.Need(bot, ware.Item);
            if (pull > 0f)
            {
                choices.Add(CrewGoal.Pastime(affordable ? Deed.Buy : Deed.Want, ware.Merchant, ware, pull));
            }
        }

        if (known != before)
        {
            FlyWallets.Remember(bot, known);
        }

        goals.AddRange(choices.OrderByDescending(static goal => goal.Strength).Take(Choices));
    }

    public static bool Possible(AICharacter bot, FlyCrewController crew, CrewGoal goal) =>
        crew.Ashore && goal.Thing is Ware { Merchant: { IsDead: false, Removed: false } } ware && Wanted(bot, ware.Item) &&
        bot.Wallet.Balance >= ware.Price == (goal.Deed == Deed.Buy);

    public static Leisure Start(Character bot, AIObjectiveManager manager, CrewGoal goal) => new Errand(bot, manager, goal.Deed, (Ware)goal.Thing!);

    public static void Gossip(Character bot, Character peer)
    {
        var told = Hopes.Talk(FlyWallets.Hopes(peer));
        Hear(peer, Hopes.Talk(FlyWallets.Hopes(bot)));
        Hear(bot, told);
    }

    public static string? Saving(Character bot) => Hopes.Wished(FlyWallets.Hopes(bot)) is { } wish &&
        ItemPrefab.Prefabs.TryGet(wish.Item.ToIdentifier(), out var item) ? $"{item.Name}, {Money(bot.Wallet.Balance)} of {Money(wish.Price)}" : null;

    private static List<Ware> Shelves(AICharacter bot)
    {
        var shelf = shelves.GetValue(bot, static _ => new((double.NegativeInfinity, [])));
        if (Timing.TotalTime - shelf.Value.At > ShelfSeconds)
        {
            shelf.Value = (Timing.TotalTime, Market.Offers(bot, item => Wanted(bot, item)).OrderByDescending(ware => Trade.Worth(bot, ware.Item)).ToList());
        }

        return shelf.Value.Wares;
    }

    private static void Hear(Character listener, Hope? told)
    {
        if (told is { } hope && ItemPrefab.Prefabs.TryGet(hope.Item.ToIdentifier(), out var item) && Wanted(listener, item))
        {
            FlyWallets.Remember(listener, Hopes.Note(FlyWallets.Hopes(listener), hope.Item, hope.Seller, hope.Price, again: true));
        }
    }

    private static Hope[] Sight(Character bot, Hope[] known, Ware ware)
    {
        string item = ware.Item.Identifier.Value;
        var when = seen.GetOrCreateValue(bot);
        bool again = !when.TryGetValue(item, out double last) || Timing.TotalTime - last > AgainSeconds;
        when[item] = Timing.TotalTime;

        return again || Hopes.Find(known, item) is { } hope && hope.Price != ware.Price
            ? Hopes.Note(known, item, Seller(ware), ware.Price, again)
            : known;
    }

    private static string Seller(Ware ware) => ware.Merchant.MerchantIdentifier.Value;
    private static LocalizedString Money(int amount) => TextManager.FormatCurrency(amount);
}
