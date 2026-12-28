using System;
using System.Linq;
using System.Net.Http;
using Coflnet.Sky.Core.Services;
using Coflnet.Sky.PlayerState.Client.Api;
using NSubstitute.ExceptionExtensions;
using System.Threading;
using Coflnet.Sky.Api.Client.Api;
using NSubstitute;
using System.Threading.Tasks;
using Coflnet.Sky.Crafts.Controllers;
using Coflnet.Sky.Crafts.Models;
using Coflnet.Sky.Crafts.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace SkyCrafts.Tests;

public class UpdaterServiceTests
{
    [Theory]
    [InlineData(86_000_000, 1, 86_000_000)]
    [InlineData(60_000_000, 1, 60_000_000)] // cheaper listing removes the flip
    [InlineData(94_080_000, 1, 87_000_000)] // median ceiling still applies
    [InlineData(200_000_000, 0, 67_840_000)] // no active listing
    [InlineData(0, -1, 67_840_000)] // timeout
    public async Task HighMarginAuctionCraftsUseCurrentSellQuotes(double sell, int available, double expected)
    {
        const string tag = "WOLFHOUND_LEGGINGS";
        var api = Substitute.For<IPricesApi>();
        api.ApiItemPriceItemTagCurrentGetAsync(tag, 1, 0, cancellationToken: Arg.Is<CancellationToken>(t => t.CanBeCanceled))
            .Returns(_ => available < 0 ? Task.FromException<Coflnet.Sky.Api.Client.Model.CurrentPrice>(new TaskCanceledException())
                : Task.FromResult(new Coflnet.Sky.Api.Client.Model.CurrentPrice { IsAh = true, Available = available, Sell = sell }));
        var updater = new UpdaterService(null!, null!, NullLogger<UpdaterService>.Instance, null!, null!, api, null!, null!, null!, null!);
        var craft = new ProfitableCraft { ItemId = tag, Type = "crafting", CraftCost = 62_560_000,
            SellPrice = 67_840_000, Median = 79_000_000, Volume = 9.5 };

        await updater.ApplySalePrice(craft);

        Assert.Equal(expected, craft.SellPrice, 4);
        Assert.Equal(62_560_000, craft.CraftCost);
        if (available < 0)
        {
            for (var i = 0; i < 5; i++)
                await updater.ApplySalePrice(craft);
            Assert.Equal(3, api.ReceivedCalls().Count());
        }
    }

    [Theory]
    [InlineData("crafting", true, 10, 100_000_000)]
    [InlineData("forge", false, 10, 100_000_000)]
    [InlineData("crafting", false, 2, 100_000_000)]
    [InlineData("crafting", false, 10, 100)]
    public async Task OtherOutputsKeepTheBatchEstimateAndVolumeCeiling(string type, bool bazaar, int volume, int cost)
    {
        var api = Substitute.For<IPricesApi>();
        var updater = new UpdaterService(null!, null!, NullLogger<UpdaterService>.Instance, null!, null!, api, null!, null!, null!, null!);
        if (bazaar)
            updater.BazaarItems.Add("ITEM");
        var craft = new ProfitableCraft { ItemId = "ITEM", Type = type, CraftCost = cost, SellPrice = 2e9, Median = 2e9f, Volume = volume };

        await updater.ApplySalePrice(craft);

        Assert.Equal(cost * (volume + 1), craft.SellPrice);
        Assert.Empty(api.ReceivedCalls());
    }

    [Theory]
    [InlineData(true, 100_000, 98_900, false)] // 1.25% bazaar tax, not the 1% of a cheap auction
    [InlineData(true, 100_000, 98_700, true)]
    [InlineData(false, 500_000, 494_000, true)]
    [InlineData(false, 1_000_000, 989_000, true)]
    [InlineData(false, 10_000_000, 9_750_000, false)]
    public void ProfitableCraftsCoverTheTax(bool bazaar, double sellPrice, double cost, bool shown)
    {
        var updater = new UpdaterService(null!, null!, NullLogger<UpdaterService>.Instance, null!, null!, null!, null!, null!, null!, null!);
        if (bazaar)
            updater.BazaarItems.Add("ITEM");
        updater.Crafts["ITEM"] = new ProfitableCraft { ItemId = "ITEM", Type = "crafting", CraftCost = cost, SellPrice = sellPrice, Volume = 5, Ingredients = [] };

        var controller = new CraftsController(NullLogger<CraftsController>.Instance, updater, null!, null!);

        Assert.Equal(shown, controller.GetProfitable().Any());
    }

    private sealed class EmptyItems : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => Task.FromResult(new HttpResponseMessage { Content = new StringContent("""{"items":[]}""") });
    }

    [Theory]
    [InlineData(true, "crafting")]
    [InlineData(false, "crafting")]
    [InlineData(false, "npc_shop")]
    public async Task FailedRecipeLookupKeepsCostsAndOnlySuggestsPreviouslyCheckedRecipes(bool known, string type)
    {
        var items = Substitute.For<IItemsApi>();
        items.ApiItemsRecipeTagGetAsync("ITEM").ThrowsAsync(new HttpRequestException());
        using var http = new HttpClient(new EmptyItems());
        var requirements = new RequirementService(null!, items, NullLogger<RequirementService>.Instance,
            new HypixelItemService(http, NullLogger<HypixelItemService>.Instance));
        var updater = new UpdaterService(null!, null!, NullLogger<UpdaterService>.Instance, null!, null!, null!, null!, requirements, null!, null!) { IteratedAll = true };
        var controller = new CraftsController(NullLogger<CraftsController>.Instance, updater, null!, null!);
        updater.Crafts["ITEM"] = known
            ? new ProfitableCraft { Type = type, Ingredients = [], ReqSkill = new() { Name = "Mining", Level = 10 } }
            : new ProfitableCraft { Unobtainable = true, CraftCost = 1 };
        var craft = new ProfitableCraft { ItemId = "ITEM", Type = type, CraftCost = 100, SellPrice = 500, Volume = 5, Ingredients = [], ReqCollection = new() };

        await updater.PublishCraft(new ItemData { internalname = "ITEM" }, craft);

        await items.Received().ApiItemsRecipeTagGetAsync("ITEM");
        Assert.Equal(100, controller.GetUnitCosts().Value!["ITEM"].Cost);
        Assert.Single(controller.GetAll());
        var suggestions = type == "crafting" ? controller.GetProfitable() : controller.GetProfitableNpc();
        Assert.Equal(known, suggestions.Any());
        if (known)
            Assert.Equal(10, Assert.Single(suggestions).ReqSkill.Level);
    }

    [Fact]
    public async Task CachedRecipeDoesNotReplaceCurrentCollectionWithPreviousOne()
    {
        var items = Substitute.For<IItemsApi>();
        items.ApiItemsRecipeTagGetAsync("ITEM").Returns(new System.Collections.Generic.List<Coflnet.Sky.PlayerState.Client.Model.Recipe>());
        using var http = new HttpClient(new EmptyItems());
        var requirements = new RequirementService(null!, items, NullLogger<RequirementService>.Instance,
            new HypixelItemService(http, NullLogger<HypixelItemService>.Instance));
        foreach (var name in new[] { "Diamond", "Gold" })
        {
            var craft = new ProfitableCraft { ItemId = "ITEM", Ingredients = [], ReqCollection = new() { Name = name } };
            await requirements.AssignRequirements(new ItemData { internalname = "ITEM" }, craft, null!);
            Assert.Equal(name, craft.ReqCollection.Name);
        }
        await items.Received(1).ApiItemsRecipeTagGetAsync("ITEM");
    }

    [Fact]
    public void SwitchingToASubcraftRequiresNewUnlockChecks()
    {
        var old = new ProfitableCraft { Ingredients = [new Ingredient { ItemId = "PART" }] };
        var current = new ProfitableCraft { Ingredients = [new Ingredient { ItemId = "PART", Type = "craft" }] };
        Assert.True(current.WithPreviousRequirements(old).RequirementsPending);
    }

    [Fact]
    public void UnitCostsPublishObtainablePositiveFiniteQuotes()
    {
        var updater = new UpdaterService(null!, null!, NullLogger<UpdaterService>.Instance,
            null!, null!, null!, null!, null!, null!, null!);
        var controller = new CraftsController(NullLogger<CraftsController>.Instance, updater, null!, null!);
        var publishedAt = DateTime.UtcNow;
        updater.Crafts["PAPER"] = new() { CraftCost = 25, LastUpdated = publishedAt };
        updater.Crafts["UNAVAILABLE"] = new() { CraftCost = 100, Unobtainable = true };
        updater.Crafts["INVALID"] = new() { CraftCost = double.PositiveInfinity };
        updater.Crafts["NO_RECIPE"] = new() { CraftCost = 0 };
        updater.Crafts["IRON_CHEST"] = new() { Type = "carpentry", CraftCost = 240_000_000, Unobtainable = true, LastUpdated = publishedAt };
        Assert.Equal(503, Assert.IsType<Microsoft.AspNetCore.Mvc.StatusCodeResult>(controller.GetUnitCosts().Result).StatusCode);
        updater.IteratedAll = true;
        var quotes = controller.GetUnitCosts().Value!;
        Assert.Equal(2, quotes.Count);
        Assert.Equal(new CraftsController.PublishedUnitCost(25, publishedAt), quotes["PAPER"]);
        Assert.Equal(new CraftsController.PublishedUnitCost(null, publishedAt, 10_000), quotes["IRON_CHEST"]);
    }

    [Fact]
    public void ParallelCraftUpdates_PreserveEveryItemWithoutDuplicateIds()
    {
        var updater = new UpdaterService(null!, null!, NullLogger<UpdaterService>.Instance,
            null!, null!, null!, null!, null!, null!, null!);
        var controller = new CraftsController(NullLogger<CraftsController>.Instance, updater, null!, null!);

        Parallel.For(0, 30_000, new ParallelOptions { MaxDegreeOfParallelism = 3 }, i =>
        {
            var tag = "ITEM_" + i;
            updater.Crafts[tag] = new ProfitableCraft { ItemId = tag, CraftCost = i + 1 };
            updater.Crafts["FEATHER_ARTIFACT"] = new ProfitableCraft { ItemId = "FEATHER_ARTIFACT", CraftCost = i + 1 };
        });
        var latest = new ProfitableCraft { ItemId = "FEATHER_ARTIFACT", CraftCost = 50_000 };
        updater.Crafts[latest.ItemId] = latest;

        var crafts = controller.GetAll().ToDictionary(c => c.ItemId);
        Assert.Equal(30_001, crafts.Count);
        Assert.Same(latest, crafts[latest.ItemId]);
        Assert.All(Enumerable.Range(0, 30_000), i => Assert.Equal(i + 1, crafts["ITEM_" + i].CraftCost));
    }

    [Theory]
    [InlineData("all")]
    [InlineData("profit")]
    [InlineData("npc")]
    public void CraftResponse_UsesSnapshotWhileCacheChanges(string endpoint)
    {
        var updater = new UpdaterService(null!, null!, NullLogger<UpdaterService>.Instance,
            null!, null!, null!, null!, null!, null!, null!);
        var controller = new CraftsController(NullLogger<CraftsController>.Instance, updater, null!, null!);
        var original = new ProfitableCraft
        {
            ItemId = "FEATHER_ARTIFACT", CraftCost = 100, SellPrice = 1_000, Volume = 10,
            Ingredients = Array.Empty<Ingredient>(), Type = endpoint == "npc" ? "npc" : "crafting"
        };
        updater.Crafts[original.ItemId] = original;
        var response = endpoint switch
        {
            "profit" => controller.GetProfitable(),
            "npc" => controller.GetProfitableNpc(),
            _ => controller.GetAll()
        };

        updater.Crafts[original.ItemId] = new ProfitableCraft
        {
            ItemId = original.ItemId, CraftCost = 200, SellPrice = 1_000, Volume = 10,
            Ingredients = Array.Empty<Ingredient>(), Type = original.Type
        };
        updater.Crafts["ASPECT_OF_THE_VOID"] = new ProfitableCraft
        {
            ItemId = "ASPECT_OF_THE_VOID", CraftCost = 500, SellPrice = 2_000, Volume = 10,
            Ingredients = Array.Empty<Ingredient>(), Type = original.Type
        };

        Assert.Same(original, Assert.Single(response));
        Assert.Equal(2, controller.GetAll().Count());
    }
}
