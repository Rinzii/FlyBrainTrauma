using Barotrauma;
using Microsoft.Xna.Framework;

namespace FlyBrainTrauma;

internal sealed partial class ComputeSetting
{
    public override void CreateUI()
    {
        if (choices.Length == 0)
        {
            base.CreateUI();
            return;
        }

        MainUI = new GUIFrame(new RectTransform(new Vector2(1f, 0.12f), null), style: null);
        var group = new GUILayoutGroup(new RectTransform(Vector2.One, MainUI.RectTransform));
        new GUITextBlock(new RectTransform(new Vector2(1f, 0.4f), group.RectTransform), Label);
        var menu = new GUIDropDown(new RectTransform(new Vector2(1f, 0.6f), group.RectTransform), elementCount: choices.Length);
        foreach (var choice in choices)
        {
            menu.AddItem(choice.Label, choice.Value);
        }

        menu.SelectItem(PendingValue);
        menu.OnSelected = (_, selection) =>
        {
            PendingValue = (int)selection;
            return true;
        };

        menu.OnAddedToGUIUpdateList += component =>
        {
            if (menu.SelectedData is not int selected || selected != PendingValue)
            {
                menu.SelectItem(PendingValue);
            }

            component.Enabled = CanClientEdit;
        };
    }
}
