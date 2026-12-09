using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Bazaar.Client.Api;
using Coflnet.Sky.Bazaar.Client.Model;
using Coflnet.Sky.Crafts.Services;
using Coflnet.Sky.PlayerState.Client.Api;
using Coflnet.Sky.PlayerState.Client.Model;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Xunit;

namespace SkyCrafts.Tests;

/// <summary>Covers the rolling top buy order average the buy order channel is priced from.</summary>
public class TopBuyOrderAverageTests
{
    private const string Sphere = "NULL_SPHERE";
    private static readonly DateTime T0 = new(2026, 12, 9, 0, 45, 0, DateTimeKind.Utc);

    private static ItemPrice Price(double topBuyOrder, string tag = Sphere)
        => new(tag, buyPrice: 297, dailyBuyVolume: 300_000, dailySellVolume: 7_000_000, sellPrice: topBuyOrder);

    [Fact]
    public void AveragesSamplesWithinTheWindow()
    {
        var average = new TopBuyOrderAverage();
        average.Record([Price(240)], T0);
        average.Record([Price(250)], T0.AddSeconds(20));
        average.Record([Price(260)], T0.AddSeconds(40));

        Assert.Equal(250, average.Average(Sphere, 999, T0.AddMinutes(1)), 6);
    }

    /// <summary>A single crashed snapshot only weighs in with its share of the window instead of deciding the price.</summary>
    [Fact]
    public void OneDippedSnapshotDoesNotDecideThePrice()
    {
        var average = new TopBuyOrderAverage();
        for (var i = 0; i < 14; i++)
            average.Record([Price(250)], T0.AddSeconds(20 * i));
        average.Record([Price(2.4)], T0.AddSeconds(20 * 14));

        var result = average.Average(Sphere, 2.4, T0.AddSeconds(20 * 14));
        Assert.Equal((14 * 250 + 2.4) / 15, result, 6);
        Assert.True(result > 230);
    }

    /// <summary>
    /// Replay of 2026-12-09: the Null Sphere buy side was wiped for 40 minutes (top order 2.1 to 2.4). A crash that
    /// lasts the whole window is a real market state, the low samples count at their value.
    /// </summary>
    [Fact]
    public void SustainedLowPricesAreKept()
    {
        var average = new TopBuyOrderAverage();
        var observed = new[] { 2.1, 2.1, 2.1, 2.1, 2.2, 2.2, 2.3, 2.3, 2.4, 2.4, 2.4, 2.4, 2.4, 2.4, 2.4 };
        for (var i = 0; i < observed.Length; i++)
            average.Record([Price(observed[i])], T0.AddSeconds(20 * i));

        Assert.Equal(observed.Average(), average.Average(Sphere, 2.4, T0.AddSeconds(20 * (observed.Length - 1))), 6);
    }

    [Fact]
    public void SamplesOlderThanTheWindowAreDropped()
    {
        var average = new TopBuyOrderAverage();
        average.Record([Price(2.4)], T0);
        average.Record([Price(200)], T0.AddMinutes(6));

        Assert.Equal(200, average.Average(Sphere, 200, T0.AddMinutes(6)), 6);
    }

    [Fact]
    public void FallsBackToTheCurrentPriceWithoutSamples()
    {
        var average = new TopBuyOrderAverage();
        average.Record([Price(0)], T0); // no buy orders: not a sample

        Assert.Equal(251, average.Average(Sphere, 251, T0));
        Assert.Equal(17, average.Average("UNKNOWN", 17, T0));
    }

    [Fact]
    public void CloseSamplesAreSkipped()
    {
        var average = new TopBuyOrderAverage();
        average.Record([Price(100)], T0);
        average.Record([Price(1)], T0.AddSeconds(3)); // a batch read right after a poll

        Assert.Equal(100, average.Average(Sphere, 1, T0.AddSeconds(3)), 6);
    }

    /// <summary>The buy order tranche of a pass is priced from the average, not the snapshot the pass started with.</summary>
    [Fact]
    public async Task OrderTrancheUsesTheAverage()
    {
        var now = DateTime.UtcNow;
        var average = new TopBuyOrderAverage();
        for (var i = 4; i >= 1; i--)
            average.Record([Price(250)], now.AddSeconds(-20 * i));

        var playerItemsApi = Substitute.For<IItemsApi>();
        playerItemsApi.ApiItemsNpccostGetAsync().Returns(new List<NpcCost>());
        var bazaar = Substitute.For<IBazaarApi>();
        bazaar.GetAllPricesAsync().Returns(new List<ItemPrice> { Price(2.4) });
        var orderBook = Substitute.For<IOrderBookApi>();
        orderBook.GetOrderBooksAsync(Arg.Any<List<string>>()).Returns(new Dictionary<string, OrderBook>());
        var service = new CalculatorService(Substitute.For<IConfiguration>(), playerItemsApi, bazaar, orderBook, topBuyOrderAverage: average);

        var tranches = await service.GetBuyTranchesAsync(Sphere, new HashSet<string> { Sphere }, 100);

        var order = Assert.Single(tranches.Where(t => t.Source == "order"));
        Assert.Equal(((4 * 250 + 2.4) / 5 + 0.2) * 1.20, order.UnitPrice, 6);
    }
}
