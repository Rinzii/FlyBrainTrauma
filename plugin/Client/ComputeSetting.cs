using System;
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
        var shown = Array.Empty<(int Value, string Label)>();
        menu.OnSelected = (_, selection) =>
        {
            PendingValue = (int)selection;
            return true;
        };

        menu.OnAddedToGUIUpdateList += component =>
        {
            var offered = Array.FindAll(choices, choice => Offers(choice.Value));
            if (!offered.AsSpan().SequenceEqual(shown))
            {
                shown = offered;
                menu.ClearChildren();
                foreach (var choice in shown)
                {
                    menu.AddItem(choice.Label, choice.Value);
                }
            }

            if (menu.SelectedData is not int selected || selected != PendingValue)
            {
                menu.SelectItem(PendingValue);
            }

            component.Enabled = CanClientEdit;
        };
    }
}
