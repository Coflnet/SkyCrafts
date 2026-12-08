using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Crafts.Models;
using Coflnet.Sky.Crafts.Services;
using Coflnet.Sky.PlayerState.Client.Api;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using NpcCost = Coflnet.Sky.PlayerState.Client.Model.NpcCost;

namespace SkyCrafts.Tests;

public class ForgeCraftServiceTests
{
    private sealed class PricedCalculator(IConfiguration config, IItemsApi itemsApi, double platePrice) : CalculatorService(config, itemsApi)
    {
        protected override Task<PriceResponse> GetPriceFor(string itemTag, long count)
            => Task.FromResult(new PriceResponse
            {
                BuyPrice = (itemTag == "RAW" ? 10 : itemTag == "MITHRIL_PLATE" ? platePrice : 1_000_000) * count,
                SellPrice = 2_000_000,
                Available = (int)count,
                IsAh = true
            });
    }

    [Theory]
    // Plate buy price is high enough that forging still wins after the forge-hour premium.
    [InlineData(1_000_000_000, 5 * (64_800 + 21_600) + 3 * 28_800)]
    [InlineData(1, 0)]
    public async Task DrillFlipAndAcquisitionPlan_IncludeOnlySelectedNestedForgeBatches(double platePrice, long subcraftDuration)
    {
        var config = Substitute.For<IConfiguration>();
        var itemsApi = Substitute.For<IItemsApi>();
        itemsApi.ApiItemsNpccostGetAsync().Returns(new List<NpcCost>());
        var calculator = new PricedCalculator(config, itemsApi, platePrice);
        var drill = ForgeItem("TITANIUM_DRILL_2", 30, "MITHRIL_PLATE:5");
        var plate = ForgeItem("MITHRIL_PLATE", 64_800, "GOLDEN_PLATE:1");
        var golden = ForgeItem("GOLDEN_PLATE", 21_600, "INSTANT_PART:1");
        var diamond = ForgeItem("REFINED_DIAMOND", 28_800, "RAW:1");
        diamond.recipes[0].count = 2; // Synthetic batch yield verifies rounding at a deeper level.
        var instant = new ItemData { internalname = "INSTANT_PART", recipe = new Recipe { A1 = "REFINED_DIAMOND:1", count = 1 } };
        var items = new List<ItemData> { drill, plate, golden, instant, diamond };
        var lookup = items.ToDictionary(i => i.internalname);
        var craft = await calculator.GetCreaftingCost(drill, lookup, new());
        var plan = await calculator.GetAcquisitionPlanAsync(drill.internalname, 1, lookup, new(), forceCraft: true);
        var forge = new ForgeCraftService(config, NullLogger<ForgeCraftService>.Instance);

        await forge.Update(new Dictionary<string, ProfitableCraft> { [drill.internalname] = craft }, items);

        var flip = Assert.Single(forge.FlipList);
        Assert.Equal(subcraftDuration, Assert.Single(craft.Ingredients).ForgeDuration);
        Assert.Equal(30, flip.Duration);
        Assert.Equal(30 + subcraftDuration, plan.ForgeDuration);
        Assert.Equal((craft.SellPrice - (craft.CraftCost - craft.ForgeTimeCost)) / Math.Max(plan.ForgeDuration + 100, 300) * 3600, flip.ProfitPerHour, 6);
    }

    [Fact]
    public async Task TopLevelForgeStep_PremiumIsInCraftCost_ButNotInProfitPerHour()
    {
        var config = Substitute.For<IConfiguration>();
        var itemsApi = Substitute.For<IItemsApi>();
        itemsApi.ApiItemsNpccostGetAsync().Returns(new List<NpcCost>());
        var calculator = new PricedCalculator(config, itemsApi, 1_000_000);
        var item = ForgeItem("MITHRIL_PLATE", 4 * 3600, "RAW:100");
        var items = new List<ItemData> { item };
        var lookup = items.ToDictionary(i => i.internalname);
        // Raw ingredients are bought for 10 each; a 4h own forge step is the only forge time.
        var craft = await calculator.GetCreaftingCost(item, lookup, new());
        var forge = new ForgeCraftService(config, NullLogger<ForgeCraftService>.Instance);
        await forge.Update(new Dictionary<string, ProfitableCraft> { [item.internalname] = craft }, items);

        // Display name is not a known forge item, so the tier is unknown (treated as 2).
        var premium = new RealisticCraft.Options().ForgeStepPremium(0, 4);
        Assert.Equal(premium, craft.ForgeTimeCost, 6);
        Assert.Equal(1000 + premium, craft.CraftCost, 6);
        var flip = Assert.Single(forge.FlipList);
        var expected = (craft.SellPrice - 1000) / Math.Max(flip.Duration + 100, 300) * 3600;
        Assert.Equal(expected, flip.ProfitPerHour, 6);
    }

    [Fact]
    public async Task TungstenPlateFlip_DurationIsOwnForgeTime_ProfitUsesSubforgeTotal()
    {
        var config = Substitute.For<IConfiguration>();
        var itemsApi = Substitute.For<IItemsApi>();
        itemsApi.ApiItemsNpccostGetAsync().Returns(new List<NpcCost>());
        var calculator = new PricedCalculator(config, itemsApi, 1_000_000);
        // In-game: 1 Glacite Amalgamation + 4 Refined Tungsten, 3h; Refined Tungsten is a 1h forge.
        var plate = ForgeItem("TUNGSTEN_PLATE", 3 * 3600, "REFINED_TUNGSTEN:4");
        plate.recipes[0].inputs.Add("GLACITE_AMALGAMATION:1");
        var refined = ForgeItem("REFINED_TUNGSTEN", 3600, "RAW:160");
        var items = new List<ItemData> { plate, refined };
        var lookup = items.ToDictionary(i => i.internalname);
        var craft = await calculator.GetCreaftingCost(plate, lookup, new());
        var forge = new ForgeCraftService(config, NullLogger<ForgeCraftService>.Instance);

        await forge.Update(new Dictionary<string, ProfitableCraft> { [plate.internalname] = craft }, items);

        var flip = Assert.Single(forge.FlipList);
        Assert.Equal(3 * 3600, flip.Duration);
        // Forging the 4 Refined Tungsten is cheaper than buying, so their slot time still counts for profit.
        var total = 3 * 3600 + 4 * 3600;
        // Read through the serialized API shape so the regression also compiles against the old DTO.
        Assert.Equal(total, (long?)Newtonsoft.Json.Linq.JObject.FromObject(flip)["TotalDuration"]);
        Assert.Equal((craft.SellPrice - (craft.CraftCost - craft.ForgeTimeCost)) / (total + 100) * 3600, flip.ProfitPerHour, 6);
    }

    [Theory]
    [InlineData("Mithril Lantern", 2)]
    [InlineData("Glacite Lantern", 8)]
    public async Task TopLevelForgeStep_UsesTheItemsHotmTierInThePremium(string name, int tier)
    {
        var config = Substitute.For<IConfiguration>();
        var itemsApi = Substitute.For<IItemsApi>();
        itemsApi.ApiItemsNpccostGetAsync(cancellationToken: Arg.Any<System.Threading.CancellationToken>()).Returns(new List<NpcCost>());
        var calculator = new PricedCalculator(config, itemsApi, 1_000_000);
        var item = ForgeItem("SOME_LANTERN", 2 * 3600, "RAW:100");
        item.displayname = "§a" + name;
        var lookup = new List<ItemData> { item }.ToDictionary(i => i.internalname);

        var craft = await calculator.GetCreaftingCost(item, lookup, new());

        Assert.Equal(new RealisticCraft.Options().ForgeStepPremium(tier, 2), craft.ForgeTimeCost, 6);
    }

    private static ItemData ForgeItem(string tag, int duration, string input) => new()
    {
        internalname = tag,
        displayname = tag,
        recipes = new() { new NewRecipe { type = "forge", duration = duration, count = 1, inputs = new() { input } } }
    };
}
