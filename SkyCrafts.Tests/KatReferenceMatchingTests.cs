using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Client.Client;
using Coflnet.Sky.Api.Client.Model;
using Coflnet.Sky.Crafts.Controllers;
using Coflnet.Sky.Crafts.Services;
using Coflnet.Sky.Sniper.Client.Api;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using NSubstitute;
using IPricesApi = Coflnet.Sky.Api.Client.Api.IPricesApi;
using Xunit;
using KatUpgradeCost = Coflnet.Sky.Crafts.Models.KatUpgradeCost;
using KatUpgradeResult = Coflnet.Sky.Crafts.Models.KatUpgradeResult;
using PriceLookup = Coflnet.Sky.Sniper.Client.Model.PriceLookup;
using ReferencePrice = Coflnet.Sky.Sniper.Client.Model.ReferencePrice;

namespace SkyCrafts.Tests;

public class KatReferenceMatchingTests
{
    private static int Today => (DateTime.UtcNow - new DateTime(2021, 9, 25)).Days;
    private readonly KatUpgradeCost crow = new() { Name = "Crow", BaseRarity = Tier.UNCOMMON, Cost = 100_000, Hours = 1 };
    private readonly IAsynchronousClient api = Substitute.For<IAsynchronousClient>();
    private readonly IPricesApi prices = Substitute.For<IPricesApi>();
    private readonly ISniperApi sniper = Substitute.For<ISniperApi>();
    private readonly PriceLookup dump = new(lookup: []);
    private readonly List<SaveAuction> inputs = [];
    private readonly ILogger<KatUpgradeService> logger = Substitute.For<ILogger<KatUpgradeService>>();
    private readonly KatUpgradeService service;
    private readonly KatController controller;

    public KatReferenceMatchingTests()
    {
        sniper.ApiSniperDumpItemIdGetAsync("PET_CROW", cancellationToken: Arg.Any<CancellationToken>()).Returns(dump);
        ActiveBinsRequest().Returns(call =>
        {
            var options = call.Arg<RequestOptions>();
            var tag = options.PathParameters["itemTag"];
            var rarity = options.QueryParameters["Rarity"].Single();
            var matches = inputs.Where(p => p.Tag == tag && p.Tier.ToString() == rarity).ToList();
            return new ApiResponse<List<SaveAuction>>(HttpStatusCode.OK, matches);
        });
        service = new KatUpgradeService(new ConfigurationBuilder().Build(), logger,
            sniper: sniper, api: api, pricesApi: prices);
        controller = new KatController(NullLogger<KatController>.Instance, service);
    }

    private Task<ApiResponse<List<SaveAuction>>> ActiveBinsRequest() =>
        api.GetAsync<List<SaveAuction>>("/api/auctions/tag/{itemTag}/active/bin", Arg.Any<RequestOptions>(),
            cancellationToken: Arg.Any<CancellationToken>());

    private static SaveAuction Pet(long exp, int level = 1, Tier tier = Tier.UNCOMMON) => new(
        uuid: Guid.NewGuid().ToString("N"), itemName: $"[Lvl {level}] Crow", tag: "PET_CROW",
        startingBid: 1_600_000, tier: tier, bin: true,
        flatNbt: new() { ["exp"] = exp.ToString(CultureInfo.InvariantCulture) });

    private void Bins(string key, params ReferencePrice[] listings)
    {
        foreach (var listing in listings)
            listing.Day = Today;
        dump.Lookup[$" Any {key} 1"] = new(price: listings.Max(l => l.Price), lbins: [.. listings]);
    }

    private async Task<List<KatUpgradeResult>> Flips(SaveAuction input)
    {
        inputs.Add(input);
        await service.Update([crow]);
        return controller.GetProfitableKat().ToList();
    }

    [Theory]
    [InlineData(0, "0")]
    [InlineData(999_999, "0")]
    [InlineData(1_000_000, "0.3")]
    [InlineData(2_500_000, "0.3")]
    [InlineData(2_500_001, "0.6")]
    [InlineData(4_225_537, "0.6")]
    [InlineData(4_225_538, "1")]
    [InlineData(8_451_076, "2")]
    [InlineData(25_353_227, "5")]
    [InlineData(25_353_228, "6")]
    [InlineData(60_000_000, "6")]
    public void Bucket_MatchesSniperBoundaries(long exp, string expected) =>
        Assert.Equal(expected, KatReferenceMatcher.Bucket(exp, "PET_CROW", Tier.LEGENDARY));

    [Theory]
    [InlineData("PET_GOLDEN_DRAGON", 7_999_999, "0")]
    [InlineData("PET_JADE_DRAGON", 8_000_000, "0.3")]
    [InlineData("PET_ROSE_DRAGON", 20_000_000, "0.3")]
    [InlineData("PET_GOLDEN_DRAGON", 20_000_001, "0.6")]
    [InlineData("PET_JADE_DRAGON", 33_804_303, "0.6")]
    [InlineData("PET_ROSE_DRAGON", 33_804_304, "1")]
    [InlineData("PET_GOLDEN_DRAGON", 60_072_966, "2")]
    [InlineData("PET_GOLDEN_DRAGON", 250_000_000, "7")]
    public void Bucket_UsesDragonScale(string tag, long exp, string expected) =>
        Assert.Equal(expected, KatReferenceMatcher.Bucket(exp, tag, Tier.LEGENDARY));

    [Theory]
    [InlineData(Tier.COMMON, "1")]
    [InlineData(Tier.UNCOMMON, "2")]
    [InlineData(Tier.RARE, "2")]
    [InlineData(Tier.EPIC, "4")]
    [InlineData(Tier.LEGENDARY, "6")]
    [InlineData(Tier.MYTHIC, "6")]
    public void MaxedPet_CapsOverflowAtTargetRarity(Tier rarity, string expected) =>
        Assert.Equal(expected, KatReferenceMatcher.Bucket(60_000_000, "PET_CROW", rarity));

    [Theory]
    [InlineData(13_900_000)]
    [InlineData(3_500_000)]
    public async Task LevelOnePet_UsesSameBucketInsteadOfLevel71(long level71Price)
    {
        Bins("[exp, 0.3],[candyUsed, 0] RARE", new ReferencePrice(71, level71Price));
        Bins("[candyUsed, 1],[exp, 0] RARE", new ReferencePrice(1, 3_500_000));

        var input = Pet(0);
        var flip = Assert.Single(await Flips(input));

        Assert.Equal(input.Uuid, flip.OriginAuction);
        Assert.Equal("00000000000040001", flip.ReferenceAuction);
        Assert.Equal(Tier.RARE, flip.TargetRarity);
        Assert.Equal(3_500_000 - 1_600_000 - 100_000 * (1 - 0.003), flip.Profit, 6);
        Assert.False(flip.LowerExpReference);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task ExpiredSameBucketOrHigherAlone_DoesNotSetThePrice(bool expired, bool higher)
    {
        if (expired)
            dump.Lookup[" Any [exp, 0] RARE 1"] = new(price: 12_000_000, lbins: [new(1, 12_000_000, Today - 1)]);
        if (higher)
            Bins("[exp, 1] RARE", new ReferencePrice(90, 9_000_000));

        Assert.Empty(await Flips(Pet(0)));
        var cost = Assert.Single(controller.GetAllKat());
        Assert.Null(cost.ReferenceAuction);
        Assert.Equal(0, cost.Profit);
        Assert.Equal(99_700, cost.UpgradeCost);
        Assert.False(cost.LowerExpReference);
    }

    [Fact]
    public void DayOnlyDump_KeepsTodaysBinRegardlessOfListingStart()
    {
        dump.Lookup[" Any [exp, 0] RARE 1"] = new(price: 5_000_000,
            lbins: [new(1, 1_000_000, Today - 1), new(2, 2_000_000, Today, sellTime: -720), new(3, 5_000_000, Today + 1)]);

        Assert.Equal(2, new KatReferenceMatcher(dump, Tier.RARE).Choose(Pet(0)).Listing.AuctionId);
    }

    [Theory]
    [InlineData(2_000_000, -1)]
    [InlineData(1, 0)]
    [InlineData(0, 0)]
    public void ExpiredOrPlaceholderBin_CannotCapPriceOrConfirmLowerFallback(long price, int dayOffset)
    {
        dump.Lookup[" Any [exp, 0] RARE 1"] = new(price: 5_000_000,
            lbins: [new(1, price, Today + dayOffset), new(2, 5_000_000, Today)]);
        var matcher = new KatReferenceMatcher(dump, Tier.RARE);

        Assert.Null(matcher.Choose(Pet(1_000_000)));
        Assert.Equal(5_000_000, matcher.Choose(Pet(0)).Price);
    }

    [Theory]
    [InlineData(0, 0, 0, null)]
    [InlineData(0, 1, 0, null)]
    [InlineData(-1, 2, -1, null)]
    [InlineData(0, 2, 0, 9_000_000L)]
    public void NoSoldMedian_RequiresTwoDistinctLiveBins(long median, long secondId, int dayOffset, long? expected)
    {
        var listings = new List<ReferencePrice> { new(1, 12_000_000, Today) };
        if (secondId != 0)
            listings.Add(new(secondId, 9_000_000, Today + dayOffset));
        dump.Lookup[" Any [exp, 0] RARE 1"] = new(price: median, lbins: listings);
        var choice = new KatReferenceMatcher(dump, Tier.RARE).Choose(Pet(0));

        Assert.Equal(expected, choice?.Price);
    }

    [Fact]
    public async Task CheaperHigherBucket_CapsSameBucketPrice()
    {
        Bins("[exp, 0] RARE", new ReferencePrice(1, 3_500_000));
        Bins("[exp, 0.6] RARE", new ReferencePrice(79, 3_000_000));

        inputs.Add(Pet(2_000_000, 71)); // No 0.3 listing for this input to cap.
        var levelOne = Pet(0);
        var flip = Assert.Single(await Flips(levelOne));

        Assert.Equal(levelOne.Uuid, flip.OriginAuction);
        Assert.Equal(79, Coflnet.Sky.Core.AuctionService.Instance.GetId(flip.ReferenceAuction));
        Assert.Equal(3_000_000 - 1_600_000 - 99_700, flip.Profit);
        Assert.False(flip.LowerExpReference);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("0.3")]
    public async Task LoneLiveBinWithoutMedian_CapsEstablishedPrice(string bucket)
    {
        dump.Lookup[" Any [exp, 0] RARE 1"] = new(price: 2_500_000, lbins: [new(1, 3_000_000, Today)]);
        dump.Lookup[$" Any [exp, {bucket}],[candyUsed, 0] RARE 1"] = new(lbins: [new(2, 1_500_000, Today)]);

        Assert.Empty(await Flips(Pet(0)));
        var result = Assert.Single(controller.GetAllKat());
        Assert.Equal(-199_700, result.Profit);
        Assert.Equal(2, Coflnet.Sky.Core.AuctionService.Instance.GetId(result.ReferenceAuction));
    }

    [Fact]
    public void LoneLiveBinWithoutMedian_CapsLowerFallbackWithoutEstablishingPrice()
    {
        dump.Lookup[" Any [exp, 0.3] RARE 1"] = new(lbins: [new(1, 2_000_000, Today)]);
        Bins("[exp, 1] RARE", new ReferencePrice(2, 4_000_000));
        var input = Pet(1_000_000);
        Assert.Null(new KatReferenceMatcher(dump, Tier.RARE).Choose(input));

        Bins("[exp, 0] RARE", new ReferencePrice(3, 3_000_000), new ReferencePrice(4, 3_500_000));
        var choice = new KatReferenceMatcher(dump, Tier.RARE).Choose(input);
        Assert.True(choice.LowerExp);
        Assert.Equal(2_000_000, choice.Price);
    }

    [Theory]
    [InlineData(1L)]
    [InlineData(0x123456789abcdefL)]
    [InlineData(long.MinValue)]
    [InlineData(-1L)]
    public async Task SameBucket_ProducesResolvableShortAuctionId(long uid)
    {
        Bins("[exp, 0.6] RARE", new ReferencePrice(uid, 5_000_000));

        var flip = Assert.Single(await Flips(Pet(3_000_000)));

        Assert.Matches("^[0-9a-f]{17}$", flip.ReferenceAuction);
        Assert.Equal(uid, Coflnet.Sky.Core.AuctionService.Instance.GetId(flip.ReferenceAuction));
        Assert.False(flip.LowerExpReference);
    }

    [Fact]
    public async Task SameBucket_UsesTheCheapestEvenOutsideTheOldRange()
    {
        Bins("[exp, 0] RARE", new ReferencePrice(20, 5_000_000), new ReferencePrice(30, 4_000_000));
        var flip = Assert.Single(await Flips(Pet(0)));
        Assert.Equal(30, Coflnet.Sky.Core.AuctionService.Instance.GetId(flip.ReferenceAuction));
    }

    [Theory]
    [InlineData("[skin, CROW_SKIN],[exp, 0] RARE")]
    [InlineData("[exp, 0],[petItem, TIER_BOOST] RARE")]
    [InlineData("[exp, 0],[petItem, tier_boost] RARE")]
    [InlineData("[exp, 0] EPIC")]
    [InlineData("[candyUsed, 0] RARE")]
    [InlineData("[exp, invalid] RARE")]
    [InlineData("[other, [exp, 0]] RARE")]
    public async Task IneligibleKey_IsIgnored(string key)
    {
        Bins(key, new ReferencePrice(42, 5_000_000));
        Assert.Empty(await Flips(Pet(0)));
        Assert.Null(Assert.Single(controller.GetAllKat()).ReferenceAuction);
    }

    [Fact]
    public async Task TierBoostInput_IsExcludedFromQueryAndResults()
    {
        var boosted = Pet(3_000_000, 75);
        boosted.FlatNbt["heldItem"] = "PET_ITEM_TIER_BOOST";
        Bins("[exp, 0.6] RARE", new ReferencePrice(1, 4_000_000));

        Assert.Empty(await Flips(boosted));
        Assert.Null(Assert.Single(controller.GetAllKat()).OriginAuction);
        var options = Assert.IsType<RequestOptions>(Assert.Single(api.ReceivedCalls()).GetArguments()[1]);
        Assert.Equal("NOT_TIER_BOOST", Assert.Single(options.QueryParameters["PetItem"]));
    }

    [Fact]
    public void SniperDump_ParsesRealAuctionKeyAndMatchesOnlyLiveBucket()
    {
        // SkySniper/Startup.cs:40-43 and Models/AuctionKey.cs:357-359. Empty enchants leave a leading space.
        var lookup = JsonConvert.DeserializeObject<PriceLookup>("""
            {"lookup":{
              " Any [candyUsed, 0],[exp, 0] RARE 1":{"references":[{"auctionId":1,"price":3000000}],"lbins":[]},
              " Any [candyUsed, 0],[exp, 0.3] RARE 1":{
                "price":5000000,"lbins":[{"auctionId":72,"price":5000000,"day":32767,"seller":0,"buyer":0,"sellTime":0}]}
            }}
            """);
        var matcher = new KatReferenceMatcher(lookup, Tier.RARE);

        Assert.Equal(72, matcher.Choose(Pet(2_000_000, 71)).Listing.AuctionId);
        Assert.Null(matcher.Choose(Pet(0)));
    }

    [Fact]
    public async Task Dump_UsesLiveBinsAndSubtractsMaterialCosts()
    {
        var lookup = JsonConvert.DeserializeObject<PriceLookup>("""
            {"lookup":{" Any [exp, 0],[candyUsed, 0] RARE 1":{
              "price":99000000, "references":[{"auctionId":1,"price":3000000}],
              "lbins":[{"auctionId":2,"price":5000000,"day":32767}]}}}
            """);
        sniper.ApiSniperDumpItemIdGetAsync("PET_CROW", cancellationToken: Arg.Any<CancellationToken>()).Returns(lookup!);
        crow.Material = "ENCHANTED_FEATHER";
        crow.Amount = 4;
        prices.ApiItemPriceItemTagCurrentGetAsync(crow.Material, 4, cancellationToken: Arg.Any<CancellationToken>())
            .Returns(new CurrentPrice(buy: 40_000, available: 4));

        var flip = Assert.Single(await Flips(Pet(0)));

        Assert.Equal(40_000, flip.MaterialCost);
        Assert.Equal(5_000_000 - 1_600_000 - 99_700 - 40_000, flip.Profit);
        Assert.Single(prices.ReceivedCalls());
    }

    [Fact]
    public async Task LevelOnePet_CapsLoneLiveBinAtSoldMedian()
    {
        dump.Lookup[" Any [exp, 0] RARE 1"] = new(price: 3_000_000, lbins: [new(60, 12_000_000, Today)]);

        var flip = Assert.Single(await Flips(Pet(0)));

        Assert.Equal(60, Coflnet.Sky.Core.AuctionService.Instance.GetId(flip.ReferenceAuction));
        Assert.Equal(3_000_000 - 1_600_000 - 99_700, flip.Profit);
    }

    [Fact]
    public async Task MaxedTarget_AcceptsHigherBucketsOnlyAtLevel100()
    {
        Bins("[exp, 3] RARE", new ReferencePrice(3, 5_000_000));
        Bins("[exp, 4] RARE", new ReferencePrice(4, 4_000_000));
        inputs.Add(Pet(12_626_664, 100));
        var maxed = Pet(12_626_665, 100);

        var flip = Assert.Single(await Flips(maxed));

        Assert.Equal(maxed.Uuid, flip.OriginAuction);
        Assert.Equal(4, Coflnet.Sky.Core.AuctionService.Instance.GetId(flip.ReferenceAuction));
        Assert.False(flip.LowerExpReference);
    }

    [Fact]
    public async Task LegendaryRecipe_MatchesAndReportsMythic()
    {
        crow.BaseRarity = Tier.LEGENDARY;
        Bins("[exp, 0] MYTHIC", new ReferencePrice(8, 5_000_000));
        var flip = Assert.Single(await Flips(Pet(0, tier: Tier.LEGENDARY)));
        Assert.Equal(Tier.MYTHIC, flip.TargetRarity);

        dump.Lookup.Clear();
        await service.Update([crow]);
        Assert.Equal(Tier.MYTHIC, Assert.Single(controller.GetAllKat()).TargetRarity);
    }

    [Fact]
    public async Task SingleLowerListing_DoesNotSetThePrice()
    {
        Bins("[exp, 0.3] RARE", new ReferencePrice(72, 30_000_000));
        Assert.Empty(await Flips(Pet(3_000_000, 75)));
        Assert.Null(Assert.Single(controller.GetAllKat()).ReferenceAuction);
    }

    [Fact]
    public async Task DuplicateAcrossKeys_DoesNotConfirmALowerListing()
    {
        Bins("[exp, 0.3],[candyUsed, 0] RARE", new ReferencePrice(72, 30_000_000));
        Bins("[exp, 0.3],[candyUsed, 1] RARE", new ReferencePrice(72, 30_000_000));
        Assert.Empty(await Flips(Pet(3_000_000, 75)));
    }

    [Fact]
    public async Task MissingAdjacentBucket_DoesNotUseMoreDistantListings()
    {
        Bins("[exp, 0] RARE", new ReferencePrice(1, 6_000_000), new ReferencePrice(2, 7_000_000));
        Assert.Empty(await Flips(Pet(3_000_000, 75)));
    }

    [Fact]
    public async Task LowerExpFallback_IsCappedByCheaperLoneBinInLowerBucket()
    {
        dump.Lookup[" Any [exp, 0.3] RARE 1"] = new(lbins: [new(1, 3_000_000, Today), new(2, 3_500_000, Today)]);
        dump.Lookup[" Any [exp, 0.3],[candyUsed, 0] RARE 1"] = new(lbins: [new(3, 1_500_000, Today)]);

        var flips = await Flips(Pet(3_000_000, 75));

        var result = Assert.Single(controller.GetAllKat());
        Assert.Equal(-177_500, result.Profit, 6);
        Assert.True(result.LowerExpReference);
        Assert.Equal(3, Coflnet.Sky.Core.AuctionService.Instance.GetId(result.ReferenceAuction));
        Assert.Empty(flips);
    }

    [Theory]
    [InlineData(4_000_000, 90, 4_000_000)]
    [InlineData(9_000_000, 71, 7_000_000)]
    public async Task LowerExpFallback_IsCappedByCheaperHigherBucket(long higherPrice, long expectedId, long expectedPrice)
    {
        Bins("[exp, 0.3],[candyUsed, 0] RARE", new ReferencePrice(72, 30_000_000));
        Bins("[exp, 0.3],[candyUsed, 1] RARE", new ReferencePrice(71, 7_000_000));
        Bins("[exp, 0] RARE", new ReferencePrice(1, 3_000_000));
        Bins("[exp, 1] RARE", new ReferencePrice(90, higherPrice));

        var flip = Assert.Single(await Flips(Pet(3_000_000, 75)));

        Assert.Equal(expectedId, Coflnet.Sky.Core.AuctionService.Instance.GetId(flip.ReferenceAuction));
        Assert.True(flip.LowerExpReference);
        Assert.Equal(expectedPrice - 1_600_000 - 100_000 * (1 - 75 * 0.003), flip.Profit, 6);
    }

    [Fact]
    public async Task RecipeWithoutTargetListings_KeepsItsCostEntry()
    {
        var input = Pet(0);
        crow.Material = "SKYBLOCK_COIN";
        crow.Amount = 500;

        Assert.Empty(await Flips(input));
        var cost = Assert.Single(controller.GetAllKat());
        Assert.Null(cost.ReferenceAuction);
        Assert.Equal(input.Uuid, cost.OriginAuction);
        Assert.Equal(0, cost.Profit);
        Assert.Equal(99_700, cost.UpgradeCost);
        Assert.Equal(500, cost.MaterialCost);
        Assert.Equal(Tier.RARE, cost.TargetRarity);
    }

    [Fact]
    public async Task ActiveBinsServerError_LogsAndKeepsUndiscountedRecipeCost()
    {
        ActiveBinsRequest().Returns(new ApiResponse<List<SaveAuction>>(HttpStatusCode.InternalServerError, []));
        crow.Material = "SKYBLOCK_COIN";
        crow.Amount = 500;

        await service.Update([crow]);

        var cost = Assert.Single(controller.GetAllKat());
        Assert.Null(cost.OriginAuction);
        Assert.Null(cost.ReferenceAuction);
        Assert.Equal(0, cost.Profit);
        Assert.Equal(crow.Cost, cost.UpgradeCost);
        Assert.Equal(500, cost.MaterialCost);
        var error = Assert.Single(logger.ReceivedCalls(), c => c.GetArguments()[0] is LogLevel.Error);
        Assert.Equal(500, Assert.IsType<ApiException>(error.GetArguments()[3]).ErrorCode);
        Assert.Empty(sniper.ReceivedCalls());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MalformedActiveBins_LogsWarningAndKeepsCosts(bool partialResponse)
    {
        var response = new ApiResponse<List<SaveAuction>>(HttpStatusCode.OK, partialResponse ? [Pet(0)] : null!, "{broken")
            { ErrorText = "Could not deserialize active BINs" };
        ActiveBinsRequest().Returns(response);
        crow.Material = "SKYBLOCK_COIN";
        crow.Amount = 500;

        await service.Update([crow]);

        var cost = Assert.Single(controller.GetAllKat());
        Assert.Null(cost.OriginAuction);
        Assert.Null(cost.ReferenceAuction);
        Assert.Equal(crow.Cost, cost.UpgradeCost);
        Assert.Equal(500, cost.MaterialCost);
        Assert.Equal(0, cost.Profit);
        Assert.Empty(sniper.ReceivedCalls());
        Assert.Contains(logger.ReceivedCalls(), c => c.GetArguments()[0] is LogLevel.Warning
            && c.GetArguments()[2]?.ToString()?.Contains("unavailable") == true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InsufficientStockThenFailedLookup_OnlyKeepsCompleteCost(bool previousPass)
    {
        (crow.Material, crow.Amount) = ("FEATHER", 4);
        if (previousPass)
        {
            prices.ApiItemPriceItemTagCurrentGetAsync(crow.Material, 4, cancellationToken: Arg.Any<CancellationToken>())
                .Returns(new CurrentPrice(buy: 10_000, available: 4));
            await service.Update([crow]);
            Assert.Equal(10_000, Assert.Single(controller.GetAllKat()).MaterialCost);
        }
        prices.ApiItemPriceItemTagCurrentGetAsync(crow.Material, 4, cancellationToken: Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new CurrentPrice(buy: 7_500, available: 3)),
                Task.FromException<CurrentPrice>(new ApiException(500, "unavailable")));

        await service.Update([crow]);
        var afterShortage = controller.GetAllKat().SingleOrDefault()?.MaterialCost;
        await service.Update([crow]);
        var afterFailure = controller.GetAllKat().SingleOrDefault()?.MaterialCost;

        double? expected = previousPass ? 10_000 : null;
        Assert.Equal((expected, expected), (afterShortage, afterFailure));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingMaterial_OnlyPublishesPreviousCompleteCost(bool previousPass)
    {
        inputs.Add(Pet(0));
        Bins("[exp, 0] RARE", new ReferencePrice(1, 5_000_000));
        (crow.Material, crow.Amount) = ("SKYBLOCK_COIN", 500);
        (crow.Material2, crow.Amount2) = ("ENCHANTED_FEATHER", 4);
        (crow.Material3, crow.Amount3) = ("FEATHER", 1);
        prices.ApiItemPriceItemTagCurrentGetAsync(crow.Material2, 4, cancellationToken: Arg.Any<CancellationToken>())
            .Returns(new CurrentPrice(buy: 40_000, available: 4));
        if (previousPass)
        {
            prices.ApiItemPriceItemTagCurrentGetAsync(crow.Material3, 1, cancellationToken: Arg.Any<CancellationToken>())
                .Returns(new CurrentPrice(buy: 800, available: 1));
            await service.Update([crow]);
            Assert.Single(controller.GetProfitableKat());
        }
        prices.ApiItemPriceItemTagCurrentGetAsync(crow.Material3, 1, cancellationToken: Arg.Any<CancellationToken>())
            .Returns(Task.FromException<CurrentPrice>(new ApiException(500, "unavailable")));

        await service.Update([crow]);

        Assert.Empty(controller.GetProfitableKat());
        Assert.Contains(logger.ReceivedCalls(), c => c.GetArguments()[0] is LogLevel.Warning
            && c.GetArguments()[2]?.ToString()?.Contains(crow.Material3) == true);
        if (!previousPass)
        {
            Assert.Empty(controller.GetAllKat());
            return;
        }
        var cost = Assert.Single(controller.GetAllKat());
        Assert.Equal(41_300, cost.MaterialCost);
        Assert.Equal(0, cost.Profit);
        Assert.Null(cost.ReferenceAuction);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SkyApiRequests_PassCancellationTokens(bool material)
    {
        (crow.Material, crow.Amount) = ("ENCHANTED_FEATHER", 4);
        prices.ApiItemPriceItemTagCurrentGetAsync(crow.Material, 4, cancellationToken: Arg.Any<CancellationToken>())
            .Returns(new CurrentPrice(buy: 40_000, available: 4));
        await Flips(Pet(0));

        var request = Assert.Single(material ? prices.ReceivedCalls() : api.ReceivedCalls());
        Assert.True(Assert.IsType<CancellationToken>(request.GetArguments().Last()).CanBeCanceled);
    }

    [Fact]
    public async Task SkyApiOutage_StopsLiveCallsKeepsCostsAndRetriesNextPass()
    {
        (crow.Material, crow.Amount) = ("SKYBLOCK_COIN", 500);
        (crow.Material2, crow.Amount2) = ("ENCHANTED_FEATHER", 4);
        prices.ApiItemPriceItemTagCurrentGetAsync(crow.Material2, 4, cancellationToken: Arg.Any<CancellationToken>())
            .Returns(new CurrentPrice(buy: 40_000, available: 4));
        await service.Update([crow]);
        api.ClearReceivedCalls();
        prices.ClearReceivedCalls();
        ActiveBinsRequest().Returns(Task.FromCanceled<ApiResponse<List<SaveAuction>>>(new CancellationToken(true)));
        prices.ApiItemPriceItemTagCurrentGetAsync(crow.Material2, 4, cancellationToken: Arg.Any<CancellationToken>())
            .Returns(Task.FromCanceled<CurrentPrice>(new CancellationToken(true)));

        var changed = new KatUpgradeCost { Name = "Crow", BaseRarity = crow.BaseRarity, Material = crow.Material2, Amount = 8 };
        var coins = new KatUpgradeCost { Name = "Bee", Material = "SKYBLOCK_COIN", Amount = 700 };
        await service.Update([.. Enumerable.Repeat(crow, 216), changed, coins])
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.InRange(api.ReceivedCalls().Count(), 1, 5);
        Assert.InRange(prices.ReceivedCalls().Count(), 1, 5);
        Assert.Empty(sniper.ReceivedCalls());
        Assert.Equal(217, service.Results.Count);
        Assert.Equal(700, service.Results.Last().MaterialCost);
        Assert.All(service.Results.Take(216), cost =>
        {
            Assert.Equal(40_500, cost.MaterialCost);
            Assert.Equal(crow.Cost, cost.UpgradeCost);
            Assert.Null(cost.ReferenceAuction);
            Assert.Equal(0, cost.Profit);
        });
        Assert.Single(logger.ReceivedCalls(), c => c.GetArguments()[0] is LogLevel.Warning
            && c.GetArguments()[2]?.ToString()?.Contains("Skipping") == true);

        api.ClearReceivedCalls();
        await service.Update([crow]);
        Assert.Single(api.ReceivedCalls());
    }

    [Theory]
    [InlineData("Crow", true)]
    [InlineData("Crow", false)]
    [InlineData(null, false)]
    [InlineData("Missing level", true)]
    public async Task MalformedAuction_KeepsOnlyValidFlip(string? name, bool malformedFirst)
    {
        var bad = Pet(0);
        bad.ItemName = name!;
        var good = Pet(0);
        inputs.AddRange(malformedFirst ? [bad, good] : [good, bad]);
        Bins("[exp, 0] RARE", new ReferencePrice(1, 5_000_000));

        await service.Update([crow]);

        var flip = Assert.Single(controller.GetAllKat());
        Assert.Equal(good.Uuid, flip.OriginAuction);
        Assert.True(flip.Profit > 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MalformedBins_DoNotTripSkyApiCutoff(bool invalidPayload)
    {
        var bad = Pet(0);
        bad.ItemName = "Crow";
        var malformed = new ApiResponse<List<SaveAuction>>(HttpStatusCode.OK, [bad]);
        if (invalidPayload)
            malformed.ErrorText = "Could not deserialize active BINs";
        var valid = new ApiResponse<List<SaveAuction>>(HttpStatusCode.OK, [Pet(0)]);
        ActiveBinsRequest().Returns(malformed, malformed, malformed, malformed, malformed, valid);
        Bins("[exp, 0] RARE", new ReferencePrice(1, 5_000_000));

        await service.Update(Enumerable.Repeat(crow, 7));

        Assert.Equal(7, api.ReceivedCalls().Count());
        Assert.Equal(2, controller.GetProfitableKat().Count());
        Assert.Equal(7, controller.GetAllKat().Count());
    }

    [Fact]
    public async Task MissingMaterialPrice_DoesNotTripSkyApiCutoff()
    {
        (crow.Material, crow.Amount) = ("FEATHER", 1);
        prices.ApiItemPriceItemTagCurrentGetAsync(crow.Material, 1, cancellationToken: Arg.Any<CancellationToken>())
            .Returns((CurrentPrice)null!);
        var bee = new KatUpgradeCost { Name = "Bee", Cost = 500 };

        await service.Update([.. Enumerable.Repeat(crow, 5), bee]);

        Assert.Equal(6, api.ReceivedCalls().Count());
        Assert.Equal(bee, Assert.Single(controller.GetAllKat()).CoreData);
    }

    [Fact]
    public async Task DumpRequest_PassesCancellationToken()
    {
        await Flips(Pet(0));
        await sniper.Received().ApiSniperDumpItemIdGetAsync("PET_CROW",
            cancellationToken: Arg.Is<CancellationToken>(t => t.CanBeCanceled));
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task DumpFailures_LogOneErrorOnlyWhenAllFail(bool allFail, int expectedErrors)
    {
        var bee = Pet(0);
        bee.Tag = "PET_BEE";
        inputs.AddRange([Pet(0), bee]);
        sniper.ApiSniperDumpItemIdGetAsync("PET_BEE", cancellationToken: Arg.Any<CancellationToken>())
            .Returns(Task.FromException<PriceLookup>(new JsonException()));
        if (allFail)
            sniper.ApiSniperDumpItemIdGetAsync("PET_CROW", cancellationToken: Arg.Any<CancellationToken>())
                .Returns(new PriceLookup()); // A missing lookup is a contract failure. An empty one is valid.

        await service.Update([crow, new() { Name = "Bee", BaseRarity = Tier.UNCOMMON }]);

        Assert.Equal(2, controller.GetAllKat().Count());
        Assert.Equal(expectedErrors, logger.ReceivedCalls().Count(c => c.GetArguments()[0] is LogLevel.Error));
    }

    [Fact]
    public async Task MissingSniper_LogsOnceAcrossPasses()
    {
        var disabled = new KatUpgradeService(new ConfigurationBuilder().Build(), logger, api: api);
        inputs.Add(Pet(0));

        await disabled.Update([crow]);
        await disabled.Update([crow]);

        var log = Assert.Single(logger.ReceivedCalls(), c => c.GetArguments()[2]?.ToString()?.Contains("SNIPER_BASE_URL") == true);
        Assert.Equal(LogLevel.Warning, log.GetArguments()[0]);
        Assert.DoesNotContain(logger.ReceivedCalls(), c => c.GetArguments()[0] is LogLevel.Error);
        Assert.Null(Assert.Single(disabled.Results).ReferenceAuction);
    }

    [Fact]
    public async Task DumpUnavailable_KeepsCostsForEveryRarity()
    {
        sniper.ApiSniperDumpItemIdGetAsync("PET_CROW", cancellationToken: Arg.Any<CancellationToken>())
            .Returns(Task.FromException<PriceLookup>(new TimeoutException()));
        inputs.AddRange([Pet(0), Pet(0, tier: Tier.RARE)]);
        await service.Update([crow, new() { Name = "Crow", BaseRarity = Tier.RARE }]);

        Assert.Empty(controller.GetProfitableKat());
        Assert.Equal(2, controller.GetAllKat().Count());
        Assert.Single(sniper.ReceivedCalls());
        Assert.Single(logger.ReceivedCalls(), c => c.GetArguments()[0] is LogLevel.Error);
    }

    [Fact]
    public async Task RecipeWithoutInputListings_SkipsDumpAndKeepsCosts()
    {
        Bins("[exp, 0] RARE", new ReferencePrice(1, 3_500_000));
        await service.Update([crow]);
        var cost = Assert.Single(controller.GetAllKat());
        Assert.Null(cost.OriginAuction);
        Assert.Null(cost.ReferenceAuction);
        Assert.Equal(crow.Cost, cost.UpgradeCost);
        Assert.Equal(0, cost.Profit);
        Assert.Empty(sniper.ReceivedCalls());
        Assert.Contains(logger.ReceivedCalls(), c => c.GetArguments()[2]?.ToString()?.Contains("empty market") == true);
        Assert.DoesNotContain(logger.ReceivedCalls(), c => c.GetArguments()[0] is LogLevel.Warning or LogLevel.Error);
    }

    [Fact]
    public async Task MultipleRarities_OnlyRequestInputPagesFromSkyApi()
    {
        var rare = new KatUpgradeCost { Name = "Crow", BaseRarity = Tier.RARE, Hours = 2 };
        var bee = new KatUpgradeCost { Name = "Bee", BaseRarity = Tier.COMMON, Hours = 1 };
        inputs.AddRange([Pet(0), Pet(2_000_000), Pet(3_000_000), Pet(5_000_000), Pet(0, tier: Tier.RARE)]);
        Bins("[exp, 0] RARE", new ReferencePrice(1, 5_000_000));
        Bins("[exp, 0.3] RARE", new ReferencePrice(3, 5_000_000));
        Bins("[exp, 0.6] RARE", new ReferencePrice(6, 5_000_000));
        Bins("[exp, 1] RARE", new ReferencePrice(11, 5_000_000));
        Bins("[exp, 0] EPIC", new ReferencePrice(22, 6_000_000));

        await service.Update([crow, bee, rare]);

        Assert.Equal(5, controller.GetProfitableKat().Count());
        Assert.Equal(3, api.ReceivedCalls().Count());
        await sniper.Received(1).ApiSniperDumpItemIdGetAsync("PET_CROW", cancellationToken: Arg.Any<CancellationToken>());
        await sniper.DidNotReceive().ApiSniperDumpItemIdGetAsync("PET_BEE", cancellationToken: Arg.Any<CancellationToken>());

        dump.Lookup.Clear();
        await service.Update([crow]);
        Assert.Empty(controller.GetProfitableKat());
        await sniper.Received(2).ApiSniperDumpItemIdGetAsync("PET_CROW", cancellationToken: Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("6311451.414937877", 6_311_451L)]
    [InlineData("0", 0L)]
    [InlineData("1.5E7", 15_000_000L)]
    [InlineData("not a number", null)]
    [InlineData("NaN", null)]
    [InlineData("Infinity", null)]
    [InlineData("-Infinity", null)]
    [InlineData("1e400", null)]
    [InlineData("-1", null)]
    public void Exp_ReadsTheFlattenedNbtValue(string raw, long? expected)
    {
        var pet = Pet(0);
        pet.FlatNbt["exp"] = raw;
        Assert.Equal(expected, KatReferenceMatcher.Exp(pet));
    }

    [Fact]
    public async Task InputWithoutExp_IsSkipped()
    {
        var input = Pet(0);
        input.FlatNbt.Remove("exp");
        Bins("[exp, 0] RARE", new ReferencePrice(1, 5_000_000));

        Assert.Empty(await Flips(input));
        Assert.Null(Assert.Single(controller.GetAllKat()).ReferenceAuction);
    }
}
