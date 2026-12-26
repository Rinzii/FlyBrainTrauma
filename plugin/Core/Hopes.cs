using System;
using System.Collections.Generic;
using System.Linq;
using Hope = (string Item, string Seller, int Price, int Times, bool Wished);

namespace FlyBrainTrauma;

public static class Hopes
{
    public const int Capacity = 6;
    public const int Familiar = 2;

    public static Hope? Wished(Hope[] known) => known.Where(static hope => hope.Wished).Select(static hope => (Hope?)hope).FirstOrDefault();

    public static Hope? Find(Hope[] known, string item) => known.Where(hope => hope.Item == item).Select(static hope => (Hope?)hope).FirstOrDefault();

    public static Hope? Talk(Hope[] known) => known.OrderByDescending(static hope => hope.Wished).ThenByDescending(static hope => hope.Times)
        .Select(static hope => (Hope?)hope).FirstOrDefault();

    public static Hope[] Note(Hope[] known, string item, string seller, int price, bool again)
    {
        if (Find(known, item) is { } old)
        {
            return known.Select(hope => hope.Item == item ? (item, seller, price, Math.Min(old.Times + (again ? 1 : 0), Capacity), old.Wished) : hope).ToArray();
        }

        var kept = known.Length < Capacity ? known : known.OrderByDescending(static hope => hope.Wished).ThenByDescending(static hope => hope.Times).Take(Capacity - 1).ToArray();
        return [.. kept, (item, seller, price, 1, false)];
    }

    public static Hope[] Wish(Hope[] known, string item) => Find(known, item) == null ? known : known.Select(hope => hope with { Wished = hope.Item == item }).ToArray();

    public static Hope[] Drop(Hope[] known, string item) => known.Where(hope => hope.Item != item).ToArray();

    public static Hope[] Restore(IEnumerable<Hope> saved)
    {
        var known = saved.Where(static hope => hope.Item.Length > 0).DistinctBy(static hope => hope.Item).ToArray();
        string? wish = Wished(known)?.Item;
        return known.OrderByDescending(hope => hope.Item == wish).Take(Capacity)
            .Select(hope => hope with { Price = Math.Max(hope.Price, 0), Times = Math.Clamp(hope.Times, 1, Capacity), Wished = hope.Item == wish }).ToArray();
    }
}
