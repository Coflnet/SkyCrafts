using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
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
            logger.LogWarning("Kat flips disabled because SNIPER_BASE_URL is not configured");
            loggedMissingSniper = true;
        }
        var result = new List<KatUpgradeResult>();
        if (Results.Count == 0)
            Results = result;
        // UpdaterService waits for Kat. Bound intermittent failures as well as a sustained outage.
        var elapsed = Stopwatch.StartNew();
        var failedRecipes = 0;
        var skipLive = false;
        var attempted = 0;
        var anySucceeded = false;
        // Hold only one dump at a time, shared by every rarity of this pet in this pass.
        foreach (var pet in recipes.GroupBy(r => r.ItemTag))
        {
            var dump = new Lazy<Task<PriceLookup>>(() => GetDump(pet.Key));
            foreach (var item in pet)
            {
                if (!skipLive && (failedRecipes >= 5 || elapsed.Elapsed >= TimeSpan.FromMinutes(5)))
                {
                    logger.LogWarning("Skipping remaining live Kat requests. Consecutive recipes with SkyApi failures: {Failures}, elapsed: {Elapsed}",
                        failedRecipes, elapsed.Elapsed);
                    skipLive = true;
                }
                var success = await CalculateKatFlips(result, item, dump, skipLive);
                failedRecipes = success ? 0 : failedRecipes + 1;
            }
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

    private async Task<bool> CalculateKatFlips(List<KatUpgradeResult> result, KatUpgradeCost item,
        Lazy<Task<PriceLookup>> dump, bool skipLive)
    {
        var inputs = skipLive ? [] : await GetActiveBins(item);
        var (materialCost, priceRequestFailed) = await TotalMaterialCost(item, skipLive);
        if (!skipLive)
            await Task.Delay(100);
        if (materialCost is double liveCost && inputs is { Count: > 0 })
        {
            AddResults(result, item, inputs, await dump.Value, liveCost);
            return true;
        }

        // PlayerState may have changed the ingredients since the last pass. Never quote a flip on stale costs.
        materialCost ??= Results.FirstOrDefault(r => r.CoreData.Name == item.Name && r.CoreData.BaseRarity == item.BaseRarity
            && Materials(r.CoreData).SequenceEqual(Materials(item)))?.MaterialCost;
        if (materialCost is double cost)
            result.Add(SingleResult(item, inputs?.FirstOrDefault() ?? default, cost));
        return inputs != null && !priceRequestFailed;
    }

    private static Tier NextRarity(Tier rarity) => rarity == Tier.LEGENDARY ? Tier.MYTHIC : rarity + 1;

    private void AddResults(List<KatUpgradeResult> result, KatUpgradeCost item,
        List<(SaveAuction Auction, int Level)> inputs, PriceLookup dump, double materialCost)
    {
        var matcher = new KatReferenceMatcher(dump, NextRarity(item.BaseRarity));
        var before = result.Count;
        foreach (var input in inputs)
        {
            try
            {
                var choice = matcher.Choose(input.Auction);
                if (choice != null)
                    result.Add(SingleResult(item, input, materialCost, choice));
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Skipping invalid Kat auction {Auction}", input.Auction.Uuid);
            }
        }
        // /Kat/all also supplies recipe costs to FlipTracker and BackendForFrontend.
        if (result.Count == before)
            result.Add(SingleResult(item, inputs[0], materialCost));
    }

    private static KatUpgradeResult SingleResult(KatUpgradeCost item, (SaveAuction Auction, int Level) pet, double materialCost,
        KatReferenceMatcher.Choice choice = null)
    {
        var (input, level) = pet;
        var upgradeCost = item.Cost * (1 - level * 0.003);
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

    private static bool IsDependencyFailure(Exception e) =>
        e is ApiException or HttpRequestException or OperationCanceledException or TimeoutException;

    private async Task<List<(SaveAuction Auction, int Level)>> GetActiveBins(KatUpgradeCost item)
    {
        // AuctionsApi.ApiAuctionsTagItemTagActiveBinGetAsync discards its query dictionary in 0.8.1.
        var options = new RequestOptions();
        options.PathParameters.Add("itemTag", item.ItemTag);
        options.QueryParameters.Add("Rarity", item.BaseRarity.ToString());
        options.QueryParameters.Add("PetItem", "NOT_TIER_BOOST");
        await DelayForPublicApi();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var response = await api.GetAsync<List<SaveAuction>>("/api/auctions/tag/{itemTag}/active/bin", options,
                cancellationToken: timeout.Token);
            if (Configuration.DefaultExceptionFactory("ApiAuctionsTagItemTagActiveBinGet", response) is { } error)
                throw error;
            if (response.Data == null || !string.IsNullOrEmpty(response.ErrorText))
                throw new JsonException("Invalid active BIN payload");
            if (response.Data.Count == 0)
                logger.LogDebug("Kat active BINs for {Tag} {Rarity}: empty market", item.ItemTag, item.BaseRarity);
            // Kat rejects pets holding a Tier Boost. https://hypixelskyblock.minecraft.wiki/w/Kat#History
            return response.Data.Where(a => a?.FlatNbt?.GetValueOrDefault("heldItem") != "PET_ITEM_TIER_BOOST")
                .Select(a => (Auction: a, Level: PetLevel(a))).Where(p => p.Level > 0).ToList();
        }
        catch (Exception e)
        {
            logger.Log(e is ApiException ? LogLevel.Error : LogLevel.Warning, e,
                "Kat active BINs unavailable for {Tag} {Rarity}", item.ItemTag, item.BaseRarity);
            return IsDependencyFailure(e) ? null : [];
        }
    }

    private static int PetLevel(SaveAuction auction)
    {
        var match = Regex.Match(auction?.ItemName ?? "", @"^\[Lvl ([0-9]{1,3})\] \S");
        return int.TryParse(match.Groups[1].Value, out var level) ? level : 0;
    }

    private Task DelayForPublicApi() => config["API_BASE_URL"] == "https://sky.coflnet.com"
        ? Task.Delay(500) : Task.CompletedTask;

    private static (string Tag, int Count)[] Materials(KatUpgradeCost item) =>
        [(item.Material, item.Amount), (item.Material2, item.Amount2), (item.Material3, item.Amount3), (item.Material4, item.Amount4)];

    private async Task<(double? Cost, bool Failed)> TotalMaterialCost(KatUpgradeCost item, bool skipLive)
    {
        double cost = 0;
        foreach (var (tag, count) in Materials(item))
        {
            if (tag == "SKYBLOCK_COIN")
            {
                cost += count;
                continue;
            }
            if (tag == null)
                continue;
            if (skipLive)
                return (null, false);
            try
            {
                await DelayForPublicApi();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var price = await pricesApi.ApiItemPriceItemTagCurrentGetAsync(tag, count, cancellationToken: timeout.Token);
                if (price == null)
                    throw new JsonException("Missing material price");
                if (price.Available < count)
                    return (null, false);
                cost += price.Buy;
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Kat material {Material} unavailable for {Tag} {Rarity}", tag, item.ItemTag, item.BaseRarity);
                return (null, IsDependencyFailure(e));
            }
        }
        return (cost, false);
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
