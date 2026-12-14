using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Client.Api;
using Coflnet.Sky.Api.Client.Client;
using Coflnet.Sky.Api.Client.Model;
using Coflnet.Sky.Sniper.Client.Api;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using KatUpgradeCost = Coflnet.Sky.Crafts.Models.KatUpgradeCost;
using KatUpgradeResult = Coflnet.Sky.Crafts.Models.KatUpgradeResult;
using PriceLookup = Coflnet.Sky.Sniper.Client.Model.PriceLookup;

namespace Coflnet.Sky.Crafts.Services;

public class KatUpgradeService(IConfiguration config, ILogger<KatUpgradeService> logger,
    Core.Services.HypixelItemService items = null, ISniperApi sniper = null,
    IAsynchronousClient api = null, IPricesApi pricesApi = null)
{
    public List<KatUpgradeResult> Results = new();
    private List<KatUpgradeCost> current;
    private bool loggedMissingSniper;
    internal record ObservedPrice(string ItemTag, string BaseRarity, int Cost, Dictionary<string, int> Materials);

    public async Task Update() => await Update(await RefreshPrices());

    internal async Task Update(IEnumerable<KatUpgradeCost> recipes)
    {
        logger.LogInformation("start updating kat list");
        if (sniper == null && !loggedMissingSniper)
        {
            logger.LogInformation("Kat flips disabled because SNIPER_BASE_URL is not configured");
            loggedMissingSniper = true;
        }
        var result = new List<KatUpgradeResult>();
        if (Results.Count == 0)
            Results = result;
        var attempted = 0;
        var anySucceeded = false;
        // Hold only one dump at a time, shared by every rarity of this pet in this pass.
        foreach (var pet in recipes.GroupBy(r => r.ItemTag))
        {
            var dump = new Lazy<Task<PriceLookup>>(() => GetDump(pet.Key));
            foreach (var item in pet)
                await CalculateKatFlips(result, item, dump);
            if (!dump.IsValueCreated || sniper == null)
                continue;
            attempted++;
            if ((await dump.Value)?.Lookup != null)
                anySucceeded = true;
        }
        if (attempted > 0 && !anySucceeded)
            logger.LogError("All {Count} Kat sniper dumps failed. Check the dump response contract", attempted);
        Results = result;
        logger.LogInformation("done updating kat list");
    }

    private async Task<PriceLookup> GetDump(string tag)
    {
        if (sniper == null)
            return null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            return await sniper.ApiSniperDumpItemIdGetAsync(tag, cancellationToken: timeout.Token);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not load Kat references for {Tag}", tag);
            return null;
        }
    }

    private async Task CalculateKatFlips(List<KatUpgradeResult> result, KatUpgradeCost item, Lazy<Task<PriceLookup>> dump)
    {
        try
        {
            List<SaveAuction> inputs;
            try
            {
                inputs = await GetActiveBins(item);
            }
            catch (ApiException e)
            {
                logger.LogError(e, "Could not load active Kat BINs for {Tag} {Rarity}", item.ItemTag, item.BaseRarity);
                inputs = null;
            }
            if (inputs == null)
                result.Add(SingleResult(item, null, await TotalMaterialCost(item)));
            else if (inputs.Count > 0)
                AddResults(result, item, inputs, await dump.Value, await TotalMaterialCost(item));
        }
        catch (Exception e)
        {
            logger.LogError(e, "Calculating Kat flip {Name} {Rarity}", item.Name, item.BaseRarity);
            await Task.Delay(1000);
        }
        await Task.Delay(100);
    }

    private static Tier NextRarity(Tier rarity) => rarity == Tier.LEGENDARY ? Tier.MYTHIC : rarity + 1;

    private static void AddResults(List<KatUpgradeResult> result, KatUpgradeCost item,
        List<SaveAuction> inputs, PriceLookup dump, double materialCost)
    {
        var matcher = new KatReferenceMatcher(dump, NextRarity(item.BaseRarity));
        var before = result.Count;
        foreach (var input in inputs)
        {
            var choice = matcher.Choose(input);
            if (choice != null)
                result.Add(SingleResult(item, input, materialCost, choice));
        }
        // /Kat/all also supplies recipe costs to FlipTracker and BackendForFrontend.
        if (result.Count == before)
            result.Add(SingleResult(item, inputs[0], materialCost));
    }

    private static KatUpgradeResult SingleResult(KatUpgradeCost item, SaveAuction input, double materialCost,
        KatReferenceMatcher.Choice choice = null)
    {
        var upgradeCost = input == null ? item.Cost : UpgradeCost(item, input);
        return new()
        {
            OriginAuction = input?.Uuid,
            CoreData = item,
            MaterialCost = materialCost,
            UpgradeCost = upgradeCost,
            Profit = choice == null ? 0 : choice.Price - input.StartingBid - upgradeCost - materialCost,
            TargetRarity = NextRarity(item.BaseRarity),
            // SkyApi and the auction page accept the 17-hex short ID. Preserve leading zeros for AuctionService.GetId.
            ReferenceAuction = choice?.Listing.AuctionId.ToString("x16").Insert(12, "4"),
            LowerExpReference = choice?.LowerExp ?? false,
            PurchaseCost = input?.StartingBid ?? 0,
            OriginAuctionName = input?.ItemName
        };
    }

    private async Task<List<SaveAuction>> GetActiveBins(KatUpgradeCost item)
    {
        // AuctionsApi.ApiAuctionsTagItemTagActiveBinGetAsync discards its query dictionary in 0.8.1.
        var options = new RequestOptions();
        options.PathParameters.Add("itemTag", item.ItemTag);
        options.QueryParameters.Add("Rarity", item.BaseRarity.ToString());
        await DelayForPublicApi();
        var response = await api.GetAsync<List<SaveAuction>>("/api/auctions/tag/{itemTag}/active/bin", options);
        if (Configuration.DefaultExceptionFactory("ApiAuctionsTagItemTagActiveBinGet", response) is { } error)
            throw error;
        return response.Data ?? [];
    }

    private Task DelayForPublicApi() => config["API_BASE_URL"] == "https://sky.coflnet.com"
        ? Task.Delay(500) : Task.CompletedTask;

    private async Task<double> MaterialCost(string itemTag, int count)
    {
        if (itemTag == null)
            return 0;
        if (itemTag == "SKYBLOCK_COIN")
            return count;
        await DelayForPublicApi();
        var response = await pricesApi.ApiItemPriceItemTagCurrentGetAsync(itemTag, count);
        return response.Available < count ? 20_000_000_000 : response.Buy;
    }

    private async Task<double> TotalMaterialCost(KatUpgradeCost item)
    {
        var materialCost = await MaterialCost(item.Material, item.Amount);
        if (item.Material2 != null)
            materialCost += await MaterialCost(item.Material2, item.Amount2);
        if (item.Material3 != null)
            materialCost += await MaterialCost(item.Material3, item.Amount3);
        if (item.Material4 != null)
            materialCost += await MaterialCost(item.Material4, item.Amount4);
        return materialCost;
    }

    /// <summary>The Kat discount: 0.3% per level of the input pet</summary>
    private static double UpgradeCost(KatUpgradeCost item, SaveAuction auction)
    {
        var level = (float)int.Parse(Regex.Replace(auction.ItemName.Substring(0, 10), "[^0-9]", ""));
        return item.Cost * (1 - level * 0.003);
    }

    // Only the background updater calls PlayerState. Keep serving the last good snapshot during an outage.
    private async Task<List<KatUpgradeCost>> RefreshPrices()
    {
        var recipes = await Packaged();
        if (items == null || string.IsNullOrWhiteSpace(config["PLAYERSTATE_BASE_URL"]))
            return recipes;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            // PlayerState.Client 0.24 has no typed method for this endpoint yet.
            var client = new PlayerState.Client.Client.ApiClient(config["PLAYERSTATE_BASE_URL"]);
            var response = await client.GetAsync<List<ObservedPrice>>("/MenuSample/kat", new(), cancellationToken: timeout.Token);
            var prices = response.Data;
            if (prices.Count > 0)
            {
                var all = await items.GetItemsAsync().WaitAsync(timeout.Token);
                var tags = all.Where(i => !string.IsNullOrEmpty(i.Value.Name))
                    .GroupBy(i => i.Value.Name).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single().Key);
                ApplyPrices(recipes, prices, tags);
            }
            return current = recipes;
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not refresh verified Kat prices from PlayerState");
            return current ?? recipes;
        }
    }

    internal static void ApplyPrices(List<KatUpgradeCost> recipes, List<ObservedPrice> prices,
        Dictionary<string, string> tags)
    {
        foreach (var price in prices)
        {
            var recipe = recipes.FirstOrDefault(r => r.ItemTag == price.ItemTag && r.BaseRarity.ToString() == price.BaseRarity);
            if (recipe == null || price.Cost < 0 || price.Materials is not { Count: <= 4 }
                || (price.Cost == 0 && price.Materials.Count == 0)
                || price.Materials.Any(m => m.Value <= 0 || !tags.ContainsKey(m.Key)))
                continue;
            var materials = price.Materials.Select(m => (tags[m.Key], m.Value)).ToArray();
            recipe.Cost = price.Cost;
            (recipe.Material, recipe.Amount) = materials.ElementAtOrDefault(0);
            (recipe.Material2, recipe.Amount2) = materials.ElementAtOrDefault(1);
            (recipe.Material3, recipe.Amount3) = materials.ElementAtOrDefault(2);
            (recipe.Material4, recipe.Amount4) = materials.ElementAtOrDefault(3);
        }
    }

    private static async Task<List<KatUpgradeCost>> Packaged() =>
        JsonConvert.DeserializeObject<List<KatUpgradeCost>>(await File.ReadAllTextAsync("Data/KatUpgrade.json"));

    public async Task<IEnumerable<KatUpgradeCost>> GetKatUpgradeCosts() => current ?? await Packaged();
}
