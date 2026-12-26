using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Hope = (string Item, string Seller, int Price, int Times, bool Wished);

namespace FlyBrainTrauma;

internal static class FlyWallets
{
    private static BrainRoster? roster;

    public static IEnumerable<Character> Flies => roster is { } crew
        ? GameSession.GetSessionCrewCharacters(CharacterType.Bot).Where(bot => !bot.IsDead && crew.Bound(bot.Info))
        : [];

    public static void Open(BrainRoster crew) => roster = crew;

    public static void Return(Character character)
    {
        if (character is not AICharacter { IsBot: true, Info: { } info } || roster?.Money(info) is not { } balance)
        {
            return;
        }

        character.Wallet.Balance = balance;
        character.Wallet.RewardDistribution = info.LastRewardDistribution.TryUnwrap(out int cut) ? cut : 0;
    }

    public static void Enlist(AICharacter bot)
    {
        if (roster == null || roster.Money(bot.Info) != null)
        {
            return;
        }

        bot.Wallet.SetRewardDistribution(0);
        roster.Keep(bot.Info, bot.Wallet.Balance);
    }

    public static void Keep(Character fly) => roster?.Keep(fly.Info, fly.Wallet.Balance);
    public static Hope[] Hopes(Character fly) => roster?.Hopes(fly.Info) ?? [];
    public static void Remember(Character fly, Hope[] known) => roster?.Remember(fly.Info, known);
    public static Aspiration? Aim(Character fly) => roster?.Aim(fly.Info);
    public static void Aspire(Character fly, Aspiration? aim) => roster?.Aspire(fly.Info, aim);

    public static void Settle(AICharacter bot)
    {
        if (roster == null || roster.Money(bot.Info) == null)
        {
            return;
        }

        if (!GameLink.Played(bot))
        {
            roster.Keep(bot.Info, bot.Wallet.Balance);
        }
        else if (GameMain.GameSession?.Campaign is MultiPlayerCampaign campaign)
        {
            roster.Keep(bot.Info, null);
            if (bot.Wallet.RewardDistribution == 0)
            {
                bot.Wallet.SetRewardDistribution(campaign.Bank.RewardDistribution);
            }
        }
    }

    public static int Pay(int reward)
    {
        var flies = Flies.ToList();
        int left = reward;
        foreach (var fly in flies)
        {
            var others = flies.Where(other => other != fly);
            int share = Math.Min(left, Mission.GetRewardShare(fly.Wallet.RewardDistribution, others, Option<int>.Some(reward)).Amount);
            fly.Wallet.Give(share);
            Keep(fly);
            left -= share;
        }

        return left;
    }
}
