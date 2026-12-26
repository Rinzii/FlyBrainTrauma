using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class CrewBidsTests
{
    [Fact]
    public void OnlyANearerCrewmateIsAhead()
    {
        var bids = new CrewBids();
        bids.Place(1, bidder: 5, arrival: 3f, expert: false, update: 10);
        Assert.Equal((ushort)5, bids.Ahead(1, 6, 4f, false, 12));
        Assert.Null(bids.Ahead(1, 6, 2f, false, 12));
        Assert.Null(bids.Ahead(1, 5, 9f, false, 12));
        Assert.Null(bids.Ahead(2, 6, 4f, false, 12));

        bids.Place(1, bidder: 7, arrival: 8f, expert: false, update: 13);
        Assert.Equal((ushort)5, bids.Ahead(1, 6, 4f, false, 14));
        bids.Place(1, bidder: 6, arrival: 2f, expert: false, update: 15);
        Assert.Equal((ushort)6, bids.Ahead(1, 5, 3f, false, 16));
    }

    [Fact]
    public void AnExpertTakesOverOnceTheyArrive()
    {
        var bids = new CrewBids();
        bids.Place(1, bidder: 5, arrival: 0f, expert: false, update: 10);
        Assert.Null(bids.Ahead(1, 6, 9f, true, 11));

        bids.Place(1, bidder: 6, arrival: 9f, expert: true, update: 12);
        Assert.Null(bids.Ahead(1, 5, 0f, false, 13));
        bids.Place(1, bidder: 6, arrival: CrewBids.HandoverSeconds, expert: true, update: 14);
        Assert.Equal((ushort)6, bids.Ahead(1, 5, 0f, false, 15));
        Assert.Null(bids.Ahead(1, 6, 2f, true, 15));

        bids.Place(1, bidder: 7, arrival: 1f, expert: true, update: 16);
        Assert.Equal((ushort)7, bids.Ahead(1, 6, 2f, true, 17));
    }

    [Fact]
    public void AnOldBidHoldsNothing()
    {
        var bids = new CrewBids();
        bids.Place(1, bidder: 5, arrival: 3f, expert: false, update: 10);
        Assert.Equal((ushort)5, bids.Ahead(1, 6, 4f, false, 70));
        Assert.Null(bids.Ahead(1, 6, 4f, false, 71));
        bids.Place(1, bidder: 7, arrival: 8f, expert: false, update: 71);
        Assert.Equal((ushort)7, bids.Ahead(1, 6, 9f, false, 72));
        bids.Clear();
        Assert.Null(bids.Ahead(1, 6, 9f, false, 72));
    }
}
