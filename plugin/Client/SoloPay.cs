using System.Linq;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace FlyBrainTrauma;

internal static class SoloPay
{
    private static bool Playing => GameMain.IsSingleplayer && GameMain.GameSession?.Campaign != null;

    public static void Open(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(Mission), "CalculateFinalReward"), postfix: new HarmonyMethod(typeof(SoloPay), nameof(Share)));
        harmony.Patch(AccessTools.Method(typeof(TabMenu), "SelectElement"), postfix: new HarmonyMethod(typeof(SoloPay), nameof(Show)));
    }

    private static void Share(ref int? ___finalReward)
    {
        if (Playing && ___finalReward is { } reward)
        {
            ___finalReward = FlyWallets.Pay(reward);
        }
    }

    private static void Show(object userData, GUIFrame ___infoFrameHolder)
    {
        if (Playing && userData is Character character && FlyWallets.Flies.Contains(character) &&
            ___infoFrameHolder.FindChild("SelectedCharacter") is { } info)
        {
            Draw(info, character);
        }
    }

    private static void Draw(GUIComponent info, Character fly)
    {
        var frame = new GUIFrame(new RectTransform(new Vector2(1f, 0.35f), info.RectTransform, Anchor.TopLeft) { RelativeOffset = new Vector2(0f, 1.02f) });
        var layout = new GUILayoutGroup(new RectTransform(new Vector2(0.9f, 0.85f), frame.RectTransform, Anchor.Center));

        var header = new GUILayoutGroup(new RectTransform(new Vector2(1f, 0.33f), layout.RectTransform), isHorizontal: true) { Stretch = true };
        _ = new GUIImage(new RectTransform(Vector2.One, header.RectTransform, scaleBasis: ScaleBasis.BothHeight), "CrewWalletIconLarge", scaleToFit: true);
        _ = new GUITextBlock(new RectTransform(new Vector2(0.5f, 1f), header.RectTransform), TextManager.Get("crewwallet.wallet"), font: GUIStyle.LargeFont)
        {
            ToolTip = TextManager.Get("walletdescription")
        };
        _ = new GUITextBlock(new RectTransform(new Vector2(0.4f, 1f), header.RectTransform), TextManager.FormatCurrency(fly.Wallet.Balance),
            font: GUIStyle.SubHeadingFont, textAlignment: Alignment.Right)
        {
            TextGetter = () => TextManager.FormatCurrency(fly.Wallet.Balance)
        };

        var salary = new GUILayoutGroup(new RectTransform(new Vector2(1f, 0.33f), layout.RectTransform), isHorizontal: true);
        _ = new GUITextBlock(new RectTransform(new Vector2(0.5f, 1f), salary.RectTransform), TextManager.Get("crewwallet.salary"),
            font: GUIStyle.SubHeadingFont, textAlignment: Alignment.BottomLeft)
        {
            ToolTip = TextManager.Get("crewwallet.salary.tooltip")
        };
        var percent = new GUITextBlock(new RectTransform(new Vector2(0.5f, 1f), salary.RectTransform), "", textAlignment: Alignment.BottomRight);
        Describe(percent, fly, fly.Wallet.RewardDistribution);

        _ = new GUIScrollBar(new RectTransform(new Vector2(1f, 0.33f), layout.RectTransform), barSize: 0.1f, style: "GUISlider")
        {
            Range = new Vector2(0f, 1f),
            Step = 0.01f,
            BarScrollValue = fly.Wallet.RewardDistribution / 100f,
            OnMoved = (_, scroll) =>
            {
                Describe(percent, fly, Percent(scroll));
                return true;
            },
            OnReleased = (_, scroll) =>
            {
                if (fly.IsPlayer)
                {
                    return false;
                }

                fly.Wallet.SetRewardDistribution(Percent(scroll));
                return true;
            }
        };

        Transfer(frame, fly, GameMain.GameSession!.Campaign!.Bank);
    }

    private static void Transfer(GUIFrame wallet, Character fly, Wallet bank)
    {
        bool sending = false;
        var menu = new GUIFrame(new RectTransform(new Vector2(0.85f, 1f), wallet.RectTransform, Anchor.BottomCenter, Pivot.TopCenter)) { Visible = false };
        var layout = new GUILayoutGroup(new RectTransform(new Vector2(0.85f, 0.85f), menu.RectTransform, Anchor.Center));

        var sides = new GUILayoutGroup(new RectTransform(new Vector2(1f, 0.5f), layout.RectTransform), isHorizontal: true, childAnchor: Anchor.CenterLeft);
        var flyBalance = Side(sides, fly.Name, Anchor.TopLeft, Alignment.Left);
        var bankBalance = Side(sides, TextManager.Get("crewwallet.bank"), Anchor.TopRight, Alignment.Right);
        var center = new GUILayoutGroup(new RectTransform(new Vector2(1f, 0.9f), sides.RectTransform, Anchor.Center), childAnchor: Anchor.Center) { IgnoreLayoutGroups = true };
        _ = new GUIFrame(new RectTransform(new Vector2(0f, 1f), center.RectTransform, Anchor.Center), style: "VerticalLine") { IgnoreLayoutGroups = true };
        var arrow = new GUIButton(new RectTransform(Vector2.One, center.RectTransform, Anchor.Center, scaleBasis: ScaleBasis.BothHeight), style: "GUIButtonTransferArrow");

        var entry = new GUILayoutGroup(new RectTransform(new Vector2(1f, 0.25f), layout.RectTransform), childAnchor: Anchor.Center);
        var amount = new GUINumberInput(new RectTransform(new Vector2(0.5f, 1f), entry.RectTransform), NumberType.Int,
            buttonVisibility: GUINumberInput.ButtonVisibility.ForceHidden) { MinValueInt = 0 };

        var buttons = new GUILayoutGroup(new RectTransform(new Vector2(1f, 0.25f), layout.RectTransform), childAnchor: Anchor.Center);
        var row = new GUILayoutGroup(new RectTransform(new Vector2(0.75f, 1f), buttons.RectTransform), isHorizontal: true);
        var reset = new GUIButton(new RectTransform(new Vector2(0.5f, 1f), row.RectTransform), TextManager.Get("reset"), style: "GUIButtonFreeScale");
        var confirm = new GUIButton(new RectTransform(new Vector2(0.5f, 1f), row.RectTransform), TextManager.Get("confirm"), style: "GUIButtonFreeScale");

        var toggle = new GUIButton(new RectTransform(new Vector2(0.5f, 0.2f), wallet.RectTransform, Anchor.BottomCenter, Pivot.TopCenter), style: "UIToggleButtonVertical")
        {
            ToolTip = TextManager.Get("crewwallet.transfer.tooltip")
        };

        int Moved() => sending ? -amount.IntValue : amount.IntValue;
        flyBalance.TextGetter = () => TextManager.FormatCurrency(fly.Wallet.Balance + Moved());
        bankBalance.TextGetter = () => TextManager.FormatCurrency(bank.Balance - Moved());

        void Paint()
        {
            int moved = Moved();
            flyBalance.TextColor = moved > 0 ? GUIStyle.Blue : moved < 0 ? GUIStyle.Red : GUIStyle.TextColorNormal;
            bankBalance.TextColor = moved < 0 ? GUIStyle.Blue : moved > 0 ? GUIStyle.Red : GUIStyle.TextColorNormal;
            reset.Enabled = confirm.Enabled = amount.IntValue > 0;
        }

        void Refresh()
        {
            amount.MaxValueInt = (sending ? fly.Wallet : bank).Balance;
            Paint();
        }

        void Open(bool open)
        {
            menu.Visible = open;
            toggle.RectTransform.AbsoluteOffset = new Point(0, open ? -menu.Rect.Height : 0);
            Flip(toggle, open ? SpriteEffects.None : SpriteEffects.FlipVertically);
            amount.IntValue = 0;
            Refresh();
        }

        toggle.OnClicked = (_, _) =>
        {
            Open(!menu.Visible);
            return true;
        };
        arrow.OnClicked = (button, _) =>
        {
            sending = !sending;
            Flip(button, sending ? SpriteEffects.None : SpriteEffects.FlipHorizontally);
            Refresh();
            return true;
        };
        amount.OnValueChanged = _ => Paint();
        amount.OnValueEntered = _ => Refresh();
        reset.OnClicked = (_, _) =>
        {
            amount.IntValue = 0;
            Refresh();
            return true;
        };
        confirm.OnClicked = (_, _) =>
        {
            if (!Playing || !FlyWallets.Flies.Contains(fly) ||
                !(sending ? Move(fly.Wallet, bank, amount.IntValue) : Move(bank, fly.Wallet, amount.IntValue)))
            {
                return false;
            }

            FlyWallets.Keep(fly);
            Open(false);
            return true;
        };

        Flip(arrow, SpriteEffects.FlipHorizontally);
        Open(false);
    }

    internal static bool Move(Wallet from, Wallet to, int amount)
    {
        if (amount <= 0 || to.Balance > CampaignMode.MaxMoney - amount || !from.TryDeduct(amount))
        {
            return false;
        }

        to.Give(amount);
        return true;
    }

    private static GUITextBlock Side(GUILayoutGroup sides, LocalizedString name, Anchor anchor, Alignment alignment)
    {
        var side = new GUILayoutGroup(new RectTransform(new Vector2(0.5f, 1f), sides.RectTransform), childAnchor: anchor);
        _ = new GUITextBlock(new RectTransform(new Vector2(1f, 0.5f), side.RectTransform), name, font: GUIStyle.SubHeadingFont, textAlignment: Alignment.CenterY | alignment);
        return new GUITextBlock(new RectTransform(new Vector2(1f, 0.5f), side.RectTransform), "", textAlignment: alignment);
    }

    private static void Flip(GUIComponent button, SpriteEffects effects)
    {
        foreach (var child in button.Children)
        {
            child.SpriteEffects = effects;
        }
    }

    private static int Percent(float scroll) => (int)MathUtils.RoundTowardsClosest(scroll * 100f, 1f);

    private static void Describe(GUITextBlock label, Character fly, int cut)
    {
        var (_, percentage, sum) = Mission.GetRewardShare(cut, FlyWallets.Flies.Where(other => other != fly), Option<int>.None());
        bool over = sum > 100f;
        label.Text = TextManager.GetWithVariable("percentageformat", "[value]", $"{cut}");
        label.TextColor = over ? GUIStyle.Orange : GUIStyle.TextColorNormal;
        label.ToolTip = over
            ? TextManager.GetWithVariables("crewwallet.salary.over100toolitp", ("[sum]", $"{(int)sum}"), ("[newvalue]", $"{percentage}"))
            : "";
    }
}
