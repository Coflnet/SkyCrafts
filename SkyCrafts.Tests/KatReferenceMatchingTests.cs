using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Web;
using Coflnet.Sky.Api.Client.Model;
using KatUpgradeCost = Coflnet.Sky.Crafts.Models.KatUpgradeCost;
using KatUpgradeResult = Coflnet.Sky.Crafts.Models.KatUpgradeResult;
using Coflnet.Sky.Crafts.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Xunit;

namespace SkyCrafts.Tests;

/// <summary>
/// Kat keeps the pet's exp, so a Lvl 1 input must be priced against a Lvl 1-ish listing of the next rarity,
/// not against whatever listing of that rarity is cheapest (live 2026-12-14: Lvl 1 Crow priced against a Lvl 71 one).
/// </summary>
public class KatReferenceMatchingTests
{
    private const long Lvl79RareExp = 2_500_000;
    private static readonly KatUpgradeCost CrowUncommon = new() { Name = "Crow", BaseRarity = Tier.UNCOMMON, Cost = 100_000, Hours = 1 };

    [Fact]
    public async Task LevelOnePet_DoesNotUseHighXpReference()
    {
        var market = new FakeMarket(Pet("in", 1, 0, 1_600_000, Tier.UNCOMMON), Pet("lvl79", 79, Lvl79RareExp, 13_900_000, Tier.RARE));

        Assert.Empty(await market.Flips(CrowUncommon));
        var costOnly = Assert.Single(market.All);
        Assert.Null(costOnly.ReferenceAuction);
        Assert.Equal(0, costOnly.Profit);
        Assert.Equal(100_000 * (1 - 0.003), costOnly.UpgradeCost, 6);
        Assert.Equal(Tier.RARE, costOnly.TargetRarity);
    }

    [Fact]
    public async Task RecipeWithoutTargetListings_KeepsItsCostEntry()
    {
        var market = new FakeMarket(Pet("in", 1, 0, 1_600_000, Tier.UNCOMMON));

        Assert.Empty(await market.Flips(CrowUncommon));
        Assert.Equal("in", Assert.Single(market.All).OriginAuction);
    }

    [Fact]
    public async Task RecipeWithoutInputListings_HasNoEntry()
    {
        var market = new FakeMarket(Pet("lvl1", 1, 0, 3_500_000, Tier.RARE));

        Assert.Empty(await market.Flips(CrowUncommon));
        Assert.Empty(market.All);
    }

    [Fact]
    public async Task LevelOnePet_UsesComparableReference()
    {
        var market = new FakeMarket(Pet("in", 1, 0, 1_600_000, Tier.UNCOMMON),
            Pet("lvl79", 79, Lvl79RareExp, 13_900_000, Tier.RARE), Pet("lvl1", 1, 0, 3_500_000, Tier.RARE));

        var flip = Assert.Single(await market.Flips(CrowUncommon));

        Assert.Equal("lvl1", flip.ReferenceAuction);
        Assert.Equal(Tier.RARE, flip.TargetRarity);
        Assert.Equal(3_500_000 - 1_600_000 - 100_000 * (1 - 0.003), flip.Profit, 6);
    }

    [Fact]
    public async Task CheaperListingWithMoreExp_CapsTheResalePrice()
    {
        // live Bee Legendary: a lone Lvl 73 at 22M while a Lvl 80 sold for 8M, nobody buys the upgraded Lvl 77 for more
        var market = new FakeMarket(Pet("in", 1, 0, 1_600_000, Tier.UNCOMMON),
            Pet("lvl1", 1, 0, 3_500_000, Tier.RARE), Pet("lvl79", 79, Lvl79RareExp, 3_000_000, Tier.RARE));

        var flip = Assert.Single(await market.Flips(CrowUncommon));

        Assert.Equal("lvl79", flip.ReferenceAuction);
        Assert.Equal(3_000_000 - 1_600_000 - 100_000 * (1 - 0.003), flip.Profit, 6);
    }

    [Fact]
    public async Task EquallyPricedComparableListing_IsShownAsReference()
    {
        var market = new FakeMarket(Pet("in", 1, 0, 1_600_000, Tier.UNCOMMON),
            Pet("lvl79", 79, Lvl79RareExp, 3_000_000, Tier.RARE), Pet("lvl1", 1, 0, 3_000_000, Tier.RARE));

        Assert.Equal("lvl1", Assert.Single(await market.Flips(CrowUncommon)).ReferenceAuction);
    }

    [Theory]
    [InlineData(0, Tier.RARE, 0, 1_000)]
    [InlineData(100, Tier.RARE, 0, 1_110)]
    [InlineData(1_000_000, Tier.RARE, 490_000, 1_101_000)]
    [InlineData(11_000_000, Tier.RARE, 5_490_000, 12_101_000)]
    [InlineData(11_500_000, Tier.RARE, 5_740_000, long.MaxValue)]
    [InlineData(12_626_665, Tier.RARE, 6_303_332, long.MaxValue)]
    [InlineData(60_000_000, Tier.RARE, 6_303_332, long.MaxValue)]
    [InlineData(25_353_230, Tier.LEGENDARY, 12_666_615, long.MaxValue)]
    [InlineData(25_353_230, Tier.MYTHIC, 12_666_615, long.MaxValue)]
    public void ComparableRange_HalfTheExpBelowTenPercentAboveCappedAtLevel100(long exp, Tier rarity, long min, long max)
    {
        Assert.Equal(new KatReferenceMatcher.ExpRange(min, max), KatReferenceMatcher.ComparableRange(exp, rarity));
    }

    [Theory]
    [InlineData(0, 1_000, Comparable)]
    [InlineData(0, 1_001, None)] // a Lvl 1 pet is never priced by a higher level listing alone
    [InlineData(5_346, 0, Comparable)] // a Lvl 9 pet still sells like a Lvl 1 one
    [InlineData(1_000_000, 1_101_000, Comparable)]
    [InlineData(1_000_000, 1_101_001, None)]
    [InlineData(1_000_000, 490_000, Comparable)]
    [InlineData(1_000_000, 489_999, LowerExp)]
    [InlineData(1_000_000, 0, LowerExp)]
    public async Task ReferenceAtTheRangeBoundary(long inputExp, long referenceExp, string expected)
    {
        var market = new FakeMarket(Pet("in", 1, inputExp, 1_000_000, Tier.UNCOMMON), Pet("ref", 50, referenceExp, 5_000_000, Tier.RARE));

        var flip = (await market.Flips(CrowUncommon)).SingleOrDefault();

        var kind = flip == null ? None : flip.LowerExpReference ? LowerExp : Comparable;
        Assert.Equal(expected, kind);
        Assert.True(flip == null || flip.ReferenceAuction == "ref");
    }

    private const string Comparable = "comparable", LowerExp = "lower exp", None = "none";

    [Fact]
    public async Task MaxedPet_IgnoresOverflowExpAndSkinnedListings()
    {
        var skinned = Pet("skinned", 100, 60_000_000, 450_000_000, Tier.RARE);
        skinned.FlatNbt["skin"] = "CROW_SKIN";
        var market = new FakeMarket(Pet("in", 100, 60_000_000, 5_000_000, Tier.UNCOMMON), skinned, Pet("maxed", 100, 12_700_000, 9_000_000, Tier.RARE));

        var flip = Assert.Single(await market.Flips(CrowUncommon));

        Assert.Equal("maxed", flip.ReferenceAuction);
    }

    [Fact]
    public async Task OnlySkinnedComparableListing_GivesNoFlip()
    {
        var skinned = Pet("skinned", 1, 0, 450_000_000, Tier.RARE);
        skinned.FlatNbt["skin"] = "CROW_SKIN";
        var market = new FakeMarket(Pet("in", 1, 0, 1_000_000, Tier.UNCOMMON), skinned);

        Assert.Empty(await market.Flips(CrowUncommon));
    }

    [Fact]
    public async Task Level73Pet_WithOnlyLevelOneListings_IsPricedAtTheLevelOneListing()
    {
        var market = new FakeMarket(Pet("in", 73, 3_000_000, 2_000_000, Tier.UNCOMMON), Pet("lvl1", 1, 0, 9_000_000, Tier.RARE));

        var flip = Assert.Single(await market.Flips(CrowUncommon));

        Assert.Equal("lvl1", flip.ReferenceAuction);
        Assert.True(flip.LowerExpReference);
        Assert.Equal(9_000_000 - 2_000_000 - 100_000 * (1 - 73 * 0.003), flip.Profit, 6);
    }

    [Fact]
    public async Task LevelOnePet_WithOnlyHighLevelListingsBeyondThePage_GivesNoFlip()
    {
        var levelSeventyNines = Enumerable.Range(0, 12).Select(i => Pet($"lvl79-{i}", 79, Lvl79RareExp, 13_900_000 + i, Tier.RARE));
        var market = new FakeMarket([Pet("in", 1, 0, 1_600_000, Tier.UNCOMMON), .. levelSeventyNines]);

        Assert.Empty(await market.Flips(CrowUncommon));
        Assert.DoesNotContain(market.ExpFilters, f => !f.EndsWith(long.MaxValue.ToString()));
    }

    [Fact]
    public async Task LowerExpFallback_UsesTheCheapestOfTheHighestExpListingsBelowTheRange()
    {
        // input range starts at 1,490,000; listings down to 1,259,000 count as equally high as the 1.4M one
        var market = new FakeMarket(Pet("in", 75, 3_000_000, 2_000_000, Tier.UNCOMMON),
            Pet("highest", 72, 1_400_000, 8_000_000, Tier.RARE), Pet("close", 71, 1_300_000, 7_000_000, Tier.RARE),
            Pet("farther", 68, 1_000_000, 5_000_000, Tier.RARE), Pet("lvl1", 1, 0, 3_000_000, Tier.RARE));

        var flip = Assert.Single(await market.Flips(CrowUncommon));

        Assert.Equal("close", flip.ReferenceAuction);
        Assert.True(flip.LowerExpReference);
    }

    [Fact]
    public async Task LowerExpFallback_IsCappedByACheaperListingWithMoreExp()
    {
        var market = new FakeMarket(Pet("in", 75, 3_000_000, 2_000_000, Tier.UNCOMMON),
            Pet("below", 72, 1_400_000, 8_000_000, Tier.RARE), Pet("above", 90, 9_000_000, 6_000_000, Tier.RARE));

        var flip = Assert.Single(await market.Flips(CrowUncommon));

        Assert.Equal("above", flip.ReferenceAuction);
        Assert.True(flip.LowerExpReference);
    }

    [Fact]
    public async Task LowerExpListingBeyondTheCheapestPage_IsFetchedWithOneRequestPerRecipe()
    {
        var cheapLevelOnes = Enumerable.Range(0, 10).Select(i => Pet($"lvl1-{i}", 1, 0, 3_000_000 + i, Tier.RARE));
        var market = new FakeMarket([Pet("a", 75, 3_000_000, 2_000_000, Tier.UNCOMMON), Pet("b", 74, 2_600_000, 2_000_000, Tier.UNCOMMON),
            .. cheapLevelOnes, Pet("lvl68", 68, 1_200_000, 7_000_000, Tier.RARE), Pet("lvl67", 67, 1_150_000, 7_500_000, Tier.RARE)]);

        var flips = await market.Flips(CrowUncommon);

        Assert.Equal(2, flips.Count);
        Assert.All(flips, f => Assert.Equal("lvl68", f.ReferenceAuction));
        Assert.Equal("645000-1489999", Assert.Single(market.ExpFilters, f => !f.EndsWith(long.MaxValue.ToString())));
    }

    [Fact]
    public async Task ComparableListingBeyondTheCheapestPage_IsFoundWithOneExpFilteredRequest()
    {
        var cheapLevelOnes = Enumerable.Range(0, 10).Select(i => Pet($"lvl1-{i}", 1, 0, 3_000_000 + i, Tier.RARE));
        var market = new FakeMarket([Pet("a", 75, 3_000_000, 2_000_000, Tier.UNCOMMON), Pet("b", 75, 3_000_000, 2_100_000, Tier.UNCOMMON),
            .. cheapLevelOnes, Pet("lvl73", 73, 2_900_000, 9_000_000, Tier.RARE), Pet("lvl99", 99, 9_000_000, 10_000_000, Tier.RARE)]);

        var flips = await market.Flips(CrowUncommon);

        Assert.Equal(2, flips.Count);
        Assert.All(flips, f => Assert.Equal("lvl73", f.ReferenceAuction));
        Assert.Equal("1490000-9223372036854775807", Assert.Single(market.ExpFilters));
    }

    [Fact]
    public async Task LowerExpFallback_LoneHighExpOutlier_UsesTheCheapestListingBelowTheRange()
    {
        // a stale Lvl 72 at 30M next to Lvl 1s at 3M must not price a Lvl 75 pet at 30M
        var market = new FakeMarket(Pet("in", 75, 3_000_000, 2_000_000, Tier.UNCOMMON),
            Pet("stale", 72, 1_400_000, 30_000_000, Tier.RARE), Pet("lvl1-a", 1, 0, 3_000_000, Tier.RARE), Pet("lvl1-b", 1, 0, 3_100_000, Tier.RARE));

        var flip = Assert.Single(await market.Flips(CrowUncommon));

        Assert.Equal("lvl1-a", flip.ReferenceAuction);
        Assert.True(flip.LowerExpReference);
    }

    [Fact]
    public async Task LowerExpFallback_TwoCloseListings_TheCheaperWins()
    {
        var market = new FakeMarket(Pet("in", 75, 3_000_000, 2_000_000, Tier.UNCOMMON),
            Pet("stale", 72, 1_400_000, 30_000_000, Tier.RARE), Pet("close", 72, 1_380_000, 9_000_000, Tier.RARE),
            Pet("lvl1", 1, 0, 3_000_000, Tier.RARE));

        Assert.Equal("close", Assert.Single(await market.Flips(CrowUncommon)).ReferenceAuction);
    }

    [Fact]
    public async Task SkinnedListingsCannotHideAComparableListingBehindAFullPage()
    {
        var cheapLevelOnes = Enumerable.Range(0, 10).Select(i => Pet($"lvl1-{i}", 1, 0, 1_000_000 + i, Tier.RARE));
        var skinned = Enumerable.Range(0, 10).Select(i => Skinned(Pet($"skin-{i}", 73, 2_900_000, 500_000 + i, Tier.RARE)));
        var market = new FakeMarket([Pet("in", 75, 3_000_000, 2_000_000, Tier.UNCOMMON), .. cheapLevelOnes, .. skinned,
            Pet("plain", 73, 2_900_000, 9_000_000, Tier.RARE)]);

        var flip = Assert.Single(await market.Flips(CrowUncommon));

        Assert.Equal("plain", flip.ReferenceAuction);
        Assert.False(flip.LowerExpReference);
        Assert.All(market.Requests.Where(r => r.Contains("Rarity=RARE")), r => Assert.Contains("PetSkin=None", r));
    }

    [Fact]
    public async Task ManyInputsWithDistinctExp_NeedOneRequestPerMinimumPlusOneBelow()
    {
        var cheapLevelOnes = Enumerable.Range(0, 10).Select(i => Pet($"lvl1-{i}", 1, 0, 3_000_000 + i, Tier.RARE));
        var inputs = new[] { 2_000_000L, 3_000_000, 4_000_000, 5_000_000, 5_000_000 }
            .Select((exp, i) => Pet($"in-{i}", 70 + i, exp, 2_000_000, Tier.UNCOMMON));
        var market = new FakeMarket([.. inputs, .. cheapLevelOnes]);

        var flips = await market.Flips(CrowUncommon);

        Assert.Equal(5, flips.Count);
        Assert.All(flips, f => Assert.True(f.LowerExpReference));
        Assert.Equal(2 + 4 + 1, market.Requests.Count); // two pages, four distinct minimums, one below the ranges
    }

    [Fact]
    public async Task LowerExpFallback_OnAFullPage_IsCappedByACheaperListingWithMoreExp()
    {
        var cheapLevelOnes = Enumerable.Range(0, 9).Select(i => Pet($"lvl1-{i}", 1, 0, 1_000_000 + i, Tier.RARE));
        var market = new FakeMarket([Pet("in", 75, 3_000_000, 1_000_000, Tier.UNCOMMON), .. cheapLevelOnes,
            Pet("above", 95, 9_000_000, 2_000_000, Tier.RARE),
            Pet("below-a", 72, 1_400_000, 8_000_000, Tier.RARE), Pet("below-b", 71, 1_300_000, 7_500_000, Tier.RARE)]);

        var flip = Assert.Single(await market.Flips(CrowUncommon));

        Assert.Equal("above", flip.ReferenceAuction);
        Assert.True(flip.LowerExpReference);
        Assert.Contains("745000-1489999", market.ExpFilters);
    }

    [Fact]
    public async Task ShortCheapestPage_ListsEverythingSoNoExpFilteredRequest()
    {
        var market = new FakeMarket(Pet("in", 75, 3_000_000, 2_000_000, Tier.UNCOMMON), Pet("lvl1", 1, 0, 3_000_000, Tier.RARE));

        Assert.True(Assert.Single(await market.Flips(CrowUncommon)).LowerExpReference);
        Assert.Empty(market.ExpFilters);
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
    public void Exp_ReadsTheFlattenedNbtValue(string raw, long? expected)
    {
        var pet = Pet("p", 1, 0, 1, Tier.RARE);
        pet.FlatNbt["exp"] = raw;

        Assert.Equal(expected, KatReferenceMatcher.Exp(pet));
    }

    [Fact]
    public async Task InputWithoutExp_IsSkipped()
    {
        var input = Pet("in", 1, 0, 1_000_000, Tier.UNCOMMON);
        input.FlatNbt.Remove("exp");
        var market = new FakeMarket(input, Pet("lvl1", 1, 0, 5_000_000, Tier.RARE));

        Assert.Empty(await market.Flips(CrowUncommon));
    }

    private static SaveAuction Skinned(SaveAuction pet)
    {
        pet.FlatNbt["skin"] = "CROW_SKIN";
        return pet;
    }

    private static SaveAuction Pet(string uuid, int level, long exp, long price, Tier tier) => new(
        uuid: uuid,
        itemName: $"[Lvl {level}] Crow",
        tag: "PET_CROW",
        startingBid: price,
        tier: tier,
        bin: true,
        flatNbt: new() { ["exp"] = exp.ToString(CultureInfo.InvariantCulture), ["tier"] = tier.ToString() });

    /// <summary>Serves active bins like the api does: rarity and PetExp filtered, cheapest first, pages of 10</summary>
    private sealed class FakeMarket(params SaveAuction[] listings)
    {
        public List<string> ExpFilters { get; } = [];
        public List<string> Requests { get; } = [];
        /// <summary>Everything the last run produced, including cost-only entries</summary>
        public List<KatUpgradeResult> All { get; private set; } = [];

        /// <summary>The flips (results priced by a reference) of one recipe</summary>
        public async Task<List<KatUpgradeResult>> Flips(KatUpgradeCost recipe)
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["API_BASE_URL"] = "http://api.test" })
                .Build();
            var service = new KatUpgradeService(configuration, NullLogger<KatUpgradeService>.Instance) { Download = Serve };
            All = [];
            await service.CalculateKatFlips(All, recipe);
            return All.Where(r => r.ReferenceAuction != null).ToList();
        }

        private Task<string> Serve(string url)
        {
            Requests.Add(url);
            var query = HttpUtility.ParseQueryString(new Uri(url).Query);
            var rarity = Enum.Parse<Tier>(query["Rarity"]!);
            var matching = listings.Where(l => l.Tier == rarity);
            if (query["PetSkin"] == "None")
                matching = matching.Where(l => !l.FlatNbt.ContainsKey("skin"));
            if (query["PetExp"] is { } range)
            {
                ExpFilters.Add(range);
                matching = matching.Where(l => InRange(l, range));
            }
            return Task.FromResult(JsonConvert.SerializeObject(matching.OrderBy(l => l.StartingBid).Take(10).ToList()));
        }

        private static bool InRange(SaveAuction listing, string range)
        {
            var bounds = range.Split('-').Select(long.Parse).ToArray();
            var exp = long.Parse(listing.FlatNbt["exp"]);
            return exp >= bounds[0] && exp <= bounds[1];
        }
    }
}
