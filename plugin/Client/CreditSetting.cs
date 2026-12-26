using Barotrauma;
using Barotrauma.Plugins;
using Microsoft.Xna.Framework;

namespace FlyBrainTrauma;

internal sealed class CreditSetting : BooleanSetting
{
    internal const string Profile = "https://github.com/Rinzii";

    public CreditSetting() : base("fbt.credit".ToIdentifier(), false, "FlyBrainTrauma by Rinzii")
    {
        ShowInUI = true;
        SyncMode = SettingSyncMode.NoSync;
    }

    public override void CreateUI()
    {
        MainUI = new GUIFrame(new RectTransform(new Vector2(1f, 0.07f), null), style: null);
        var row = new GUILayoutGroup(new RectTransform(Vector2.One, MainUI.RectTransform), isHorizontal: true, childAnchor: Anchor.CenterLeft);
        _ = new GUITextBlock(new RectTransform(new Vector2(0.65f, 1f), row.RectTransform), Label);
        _ = new GUIButton(new RectTransform(new Vector2(0.35f, 0.9f), row.RectTransform), "GitHub", style: "GUIButtonSmall")
        {
            ToolTip = Profile,
            OnClicked = (_, _) =>
            {
                GameMain.ShowOpenUriPrompt(Profile);
                return true;
            }
        };
    }
}
