using System;
using System.Linq;
using System.Runtime.CompilerServices;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace FlyBrainTrauma;

internal static class Quality
{
    private const float Speck = 256f;
    private const float Long = 2f;
    private const float Pale = 0.2f;
    private static readonly ConditionalWeakTable<ItemPrefab, string> known = new();

    public static string Of(ItemPrefab prefab) => known.GetValue(prefab, static prefab =>
        $"{Size(prefab.Size * prefab.Scale)}{Shape(prefab.Size)}{Hold(prefab)}{Sound(prefab)}{(Glows(prefab) ? 1 : 0)}{(Masks(prefab) ? 1 : 0)}{Hue(prefab.ConfigElement.Element.GetAttributeColor("inventoryiconcolor", Color.White))}{Hue(prefab.SpriteColor)}");

    private static int Size(Vector2 size) => Math.Clamp((int)MathF.Round(MathF.Log2(MathF.Max(size.X * size.Y, 1f) / Speck)), 0, 9);

    private static int Shape(Vector2 size) => size.X > Long * size.Y ? 1 : size.Y > Long * size.X ? 2 : 0;

    private static int Hold(ItemPrefab prefab)
    {
        var slots = prefab.ConfigElement.Element.Elements().Select(static part => part.GetAttributeString("slots", "")).ToList();
        return slots.Any(static slot => slot.Contains("Head", StringComparison.OrdinalIgnoreCase)) ? 1 :
            slots.Any(static slot => slot.Contains('+')) ? 2 : slots.Any(static slot => slot.Length > 0) ? 3 : 0;
    }

    private static int Sound(ItemPrefab prefab) => Prop.Of(prefab).Playable ? 1 + (int)MathF.Min(2f, 3f * Prop.Of(prefab).Loudness) : 0;

    private static bool Glows(ItemPrefab prefab) => prefab.ConfigElement.Element.Elements().Any(static part => part.Name.LocalName == "LightComponent");

    private static bool Masks(ItemPrefab prefab) => prefab.ConfigElement.Element.Descendants().Any(static part => part.GetAttributeBool("hideface", false));

    private static int Hue(Color color)
    {
        int brightest = Math.Max(color.R, Math.Max(color.G, color.B));
        int darkest = Math.Min(color.R, Math.Min(color.G, color.B));
        if (brightest - darkest < Pale * brightest)
        {
            return 0;
        }

        return color.R == brightest ? color.G > color.B ? 1 : 2 : color.G == brightest ? color.R > color.B ? 3 : 4 : color.R > color.G ? 5 : 6;
    }
}
