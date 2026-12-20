using System.Collections.Generic;
using System.Threading.Tasks;
using Coflnet.Sky.Crafts.Models;
using Coflnet.Sky.Crafts.Services;
using Coflnet.Sky.PlayerState.Client.Api;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Xunit;

namespace SkyCrafts.Tests;

/// <summary>
/// Mk. I farming tools are bought from SkyMart for copper and can't be auctioned,
/// Mk. II and III are crafted from the previous tier and need its copper cost.
/// </summary>
public class FarmingToolCraftCostTests
{
    private sealed class FakeMarket : IMarketSource
    {
        public Dictionary<string, List<PriceTranche>> Tranches { get; } = new();
        public Task<IReadOnlyList<PriceTranche>> GetBuyTranchesAsync(string tag, long quantity, IReadOnlyList<PriceTranche> alreadyLoaded)
            => Task.FromResult<IReadOnlyList<PriceTranche>>(Tranches.TryGetValue(tag, out var t) ? t : new List<PriceTranche>());
    }

    private static ItemData NpcShop(string tag, params string[] cost) => new()
    {
        internalname = tag,
        recipes = [new NewRecipe { type = "npc_shop", inputs = [.. cost], result = tag, count = 1 }]
    };

    private static CalculatorService.RecipeSource Recipes(params ItemData[] items)
    {
        var lookup = new Dictionary<string, ItemData>();
        foreach (var item in items)
            lookup[item.internalname] = item;
        var service = new CalculatorService(Substitute.For<IConfiguration>(), Substitute.For<IItemsApi>());
        return new CalculatorService.RecipeSource(service, lookup, "MELON_DICER_2");
    }

    [Fact]
    public async Task MkTwoIsPricedFromCopperCostOfMkOne()
    {
        var recipes = Recipes(
            NpcShop("MELON_DICER", "SKYBLOCK_COPPER:250"),
            new ItemData
            {
                internalname = "MELON_DICER_2",
                recipes = [new NewRecipe
                {
                    type = "crafting", count = 1,
                    A1 = "JACOBS_TICKET:16", A2 = "ENCHANTED_MELON_BLOCK:16", A3 = "JACOBS_TICKET:16",
                    B1 = "ENCHANTED_MELON_BLOCK:16", B2 = "MELON_DICER:1", B3 = "ENCHANTED_MELON_BLOCK:16",
                    C1 = "JACOBS_TICKET:16", C2 = "ENCHANTED_MELON_BLOCK:16", C3 = "JACOBS_TICKET:16"
                }]
            });
        var market = new FakeMarket();
        market.Tranches["JACOBS_TICKET"] = [new PriceTranche(20_000, 10_000, "insta")];
        market.Tranches["ENCHANTED_MELON_BLOCK"] = [new PriceTranche(12_000, 10_000, "insta")];
        var options = new RealisticCraft.Options { CoinsPerCopper = 2000 };

        var result = await RealisticCraft.ObtainAsync("MELON_DICER_2", 1, market, recipes, options);

        Assert.True(result.Enough);
        Assert.Equal("craft", result.Method);
        var ingredients = 250 * 2000 + 64 * 20_000 + 64 * 12_000;
        Assert.InRange(result.Cost, ingredients, ingredients * 1.05);
    }

    [Fact]
    public void OnlyCopperPaidNpcShopsAreRecursive()
    {
        Assert.True(CalculatorService.IsRecursiveCraftCandidate("npc_shop",
            [new Ingredient { ItemId = "SKYBLOCK_COPPER", Count = 250 }]));
        Assert.False(CalculatorService.IsRecursiveCraftCandidate("npc_shop",
            [new Ingredient { ItemId = "SKYBLOCK_COPPER", Count = 20 }, new Ingredient { ItemId = "BASIC_GARDENING_HOE", Count = 1 }]));
        Assert.False(CalculatorService.IsRecursiveCraftCandidate("npc_shop",
            [new Ingredient { ItemId = "SKYBLOCK_COIN", Count = 5000 }]));
        Assert.True(CalculatorService.IsRecursiveCraftCandidate("crafting",
            [new Ingredient { ItemId = "ENCHANTED_MELON_BLOCK", Count = 64 }]));
    }
}
