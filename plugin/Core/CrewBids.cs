using System.Collections.Generic;

namespace FlyBrainTrauma;

public sealed class CrewBids
{
    public const float HandoverSeconds = 2f;
    private const ulong LifeUpdates = 60;

    private readonly record struct Bid(ushort Bidder, float Arrival, ulong Placed);

    private readonly Dictionary<(ulong Job, bool Expert), Bid> bids = new();

    public void Place(ulong job, ushort bidder, float arrival, bool expert, ulong update)
    {
        if (!bids.TryGetValue((job, expert), out Bid best) || best.Bidder == bidder || Expired(best, update) || arrival < best.Arrival)
        {
            bids[(job, expert)] = new Bid(bidder, arrival, update);
        }
    }

    public ushort? Ahead(ulong job, ushort bidder, float arrival, bool expert, ulong update) => expert
        ? Sooner(job, bidder, arrival, true, update)
        : Sooner(job, bidder, System.Math.Max(arrival, HandoverSeconds), true, update) ?? Sooner(job, bidder, arrival, false, update);

    private ushort? Sooner(ulong job, ushort bidder, float arrival, bool expert, ulong update) =>
        bids.TryGetValue((job, expert), out Bid best) && best.Bidder != bidder && !Expired(best, update) && best.Arrival <= arrival ? best.Bidder : null;

    public void Clear() => bids.Clear();

    private static bool Expired(in Bid bid, ulong update) => update - bid.Placed > LifeUpdates;
}
