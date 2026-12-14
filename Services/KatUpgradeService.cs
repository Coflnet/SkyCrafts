using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System;
using System.Threading.Tasks;
using Coflnet.Sky.Crafts.Models;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Coflnet.Sky.Api.Client.Model;

namespace Coflnet.Sky.Crafts.Services
{
    public class KatUpgradeService
    {
        public List<KatUpgradeResult> Results = new();
        private IConfiguration config;
        private readonly Core.Services.HypixelItemService items;
        private List<Models.KatUpgradeCost> current;
        internal record ObservedPrice(string ItemTag, string BaseRarity, int Cost, Dictionary<string, int> Materials);
        private ILogger<KatUpgradeService> logger;

        public KatUpgradeService(IConfiguration config, ILogger<KatUpgradeService> logger, Core.Services.HypixelItemService items = null)
        {
            this.config = config;
            this.items = items;
            this.logger = logger;
        }

        private static readonly HttpClient client = new();
        /// <summary>The api returns at most this many active bins per request</summary>
        private const int BinPageSize = 10;
        /// <summary>Fetches an api url, replaceable in tests</summary>
        internal Func<string, Task<string>> Download { get; init; } = url => client.GetStringAsync(url);

        public async Task Update()
        {
            var list = await RefreshPrices();
            logger.LogInformation("start updating kat list");
            var result = new List<KatUpgradeResult>();
            // List should be filled as fast as possible but not cleared after that
            if (Results.Count == 0)
                Results = result;
            foreach (var item in list)
            {
                try
                {
                    await CalculateKatFlips(result, item);
                }
                catch (Exception e)
                {
                    logger.LogError(e, $"Caclulating Kat flip {item.Name} {item.BaseRarity}");
                    await Task.Delay(1000);
                }
                await Task.Delay(100);
            }
            logger.LogInformation("done updating kat list");
            Results = result;
        }

        internal async Task CalculateKatFlips(List<KatUpgradeResult> result, Models.KatUpgradeCost item)
        {
            var rarity = item.BaseRarity;
            var upgradedRarity = (Api.Client.Model.Tier)((int)rarity + 1);
            var auctionsTask = GetActiveBins(item.ItemTag, rarity);
            var higherAuctions = await GetTargetBins(item.ItemTag, upgradedRarity);
            var auctions = await auctionsTask;
            if (auctions.Count == 0)
                return;
            var materialCost = await TotalMaterialCost(item);
            var flips = await Flips(item, upgradedRarity, auctions, higherAuctions, materialCost);
            result.AddRange(flips.Count > 0 ? flips : [CostOnlyResult(item, auctions[0], upgradedRarity, materialCost)]);
        }

        private async Task<List<KatUpgradeResult>> Flips(Models.KatUpgradeCost item, Api.Client.Model.Tier upgradedRarity,
            List<Api.Client.Model.SaveAuction> auctions, List<Api.Client.Model.SaveAuction> higherAuctions, double materialCost)
        {
            var inputs = await ListingsPerInput(item.ItemTag, upgradedRarity, auctions, higherAuctions);
            var lowerExp = await LowerExpListings(item.ItemTag, upgradedRarity, higherAuctions, inputs);
            var flips = new List<KatUpgradeResult>();
            foreach (var (input, range, listings) in inputs)
            {
                var reference = KatReferenceMatcher.Choose([.. listings, .. lowerExp], range);
                if (reference != null)
                    flips.Add(SingleResult(item, input, reference, materialCost));
            }
            return flips;
        }

        /// <summary>
        /// /Kat/all also serves the upgrade and material costs of every recipe (FlipTracker, BackendForFrontend look them up
        /// by pet and rarity). Without a listing to price a flip the recipe keeps one entry: no reference, no profit.
        /// </summary>
        private static KatUpgradeResult CostOnlyResult(Models.KatUpgradeCost item, Api.Client.Model.SaveAuction input,
            Api.Client.Model.Tier upgradedRarity, double materialCost) => new()
        {
            OriginAuction = input.Uuid,
            CoreData = item,
            MaterialCost = materialCost,
            UpgradeCost = UpgradeCost(item, input),
            Profit = 0,
            TargetRarity = upgradedRarity,
            PurchaseCost = input.StartingBid,
            OriginAuctionName = input.ItemName
        };

        private record InputListings(Api.Client.Model.SaveAuction Input, KatReferenceMatcher.ExpRange Range,
            List<Api.Client.Model.SaveAuction> Listings);

        /// <summary>
        /// The target rarity listings that decide each input's reference. <paramref name="cheapest"/> holds the cheapest
        /// listings of any exp, so when they contain a comparable one they decide. Otherwise the cheapest listings with at
        /// least the minimum exp are added (one request per distinct minimum). Inputs without exp are skipped.
        /// </summary>
        private async Task<List<InputListings>> ListingsPerInput(string itemTag, Api.Client.Model.Tier rarity,
            List<Api.Client.Model.SaveAuction> inputs, List<Api.Client.Model.SaveAuction> cheapest)
        {
            var withEnoughExp = new Dictionary<long, List<Api.Client.Model.SaveAuction>>();
            var result = new List<InputListings>();
            foreach (var input in inputs)
            {
                if (KatReferenceMatcher.Exp(input) is not long exp)
                    continue;
                var range = KatReferenceMatcher.ComparableRange(exp, rarity);
                result.Add(new(input, range, await DecidingListings(itemTag, rarity, cheapest, range, withEnoughExp)));
            }
            return result;
        }

        private async Task<List<Api.Client.Model.SaveAuction>> DecidingListings(string itemTag, Api.Client.Model.Tier rarity,
            List<Api.Client.Model.SaveAuction> cheapest, KatReferenceMatcher.ExpRange range,
            Dictionary<long, List<Api.Client.Model.SaveAuction>> withEnoughExp)
        {
            if (cheapest.Count < BinPageSize || KatReferenceMatcher.HasComparable(cheapest, range))
                return cheapest; // a short page already lists every active bin
            if (!withEnoughExp.TryGetValue(range.Min, out var listings))
                withEnoughExp[range.Min] = listings = await GetTargetBins(itemTag, rarity, range.Min, long.MaxValue);
            return [.. cheapest, .. listings];
        }

        /// <summary>
        /// Inputs without a comparable listing are priced by the highest exp listing below their range. The cheapest page
        /// only shows the cheapest of those (usually Lvl 1), so one request per recipe adds the cheapest listings just below
        /// the ranges: from half the lowest minimum up to the highest one.
        /// </summary>
        private async Task<List<Api.Client.Model.SaveAuction>> LowerExpListings(string itemTag, Api.Client.Model.Tier rarity,
            List<Api.Client.Model.SaveAuction> cheapest, List<InputListings> inputs)
        {
            if (cheapest.Count < BinPageSize)
                return [];
            var needing = inputs.Where(i => i.Range.Min > 0 && !KatReferenceMatcher.HasComparable(i.Listings, i.Range)).ToList();
            if (needing.Count == 0)
                return [];
            return await GetTargetBins(itemTag, rarity, needing.Min(i => i.Range.Min) / 2, needing.Max(i => i.Range.Min) - 1);
        }

        private async Task<double> TotalMaterialCost(Models.KatUpgradeCost item)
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

        private static KatUpgradeResult SingleResult(Models.KatUpgradeCost item, Api.Client.Model.SaveAuction auction,
            KatReferenceMatcher.Choice choice, double materialCost)
        {
            var reference = choice.Listing;
            var upgradeCost = UpgradeCost(item, auction);
            var profit = reference.StartingBid - auction.StartingBid - upgradeCost - materialCost;
            return new KatUpgradeResult()
            {
                OriginAuction = auction.Uuid,
                CoreData = item,
                MaterialCost = materialCost,
                UpgradeCost = upgradeCost,
                Profit = profit,
                TargetRarity = (Api.Client.Model.Tier)reference.Tier,
                ReferenceAuction = reference.Uuid,
                PurchaseCost = auction.StartingBid,
                OriginAuctionName = auction.ItemName,
                LowerExpReference = choice.LowerExp
            };
        }

        /// <summary>The Kat discount: 0.3% per level of the input pet</summary>
        private static double UpgradeCost(Models.KatUpgradeCost item, Api.Client.Model.SaveAuction auction)
        {
            var level = (float)int.Parse(Regex.Replace(auction.ItemName.Substring(0, 10), "[^0-9]", ""));
            return item.Cost * (1 - level * 0.003);
        }

        private async Task<List<Api.Client.Model.SaveAuction>> GetActiveBins(string itemTag, Api.Client.Model.Tier rarity)
        {
            return await GetFromApi<List<Api.Client.Model.SaveAuction>>($"/api/auctions/tag/{itemTag}/active/bin?Rarity={rarity}") ?? [];
        }

        /// <summary>
        /// Skin-free target rarity listings, optionally within an exp range. Skins are filtered by the api so they cannot
        /// fill the page of 10 and hide a plain listing behind it.
        /// </summary>
        private async Task<List<Api.Client.Model.SaveAuction>> GetTargetBins(string itemTag, Api.Client.Model.Tier rarity,
            long? minExp = null, long? maxExp = null)
        {
            var path = $"/api/auctions/tag/{itemTag}/active/bin?Rarity={rarity}&PetSkin=None";
            if (minExp != null)
                path += $"&PetExp={minExp}-{maxExp}";
            return await GetFromApi<List<Api.Client.Model.SaveAuction>>(path) ?? [];
        }

        private async Task<double> MaterialCost(string itemTag, int count)
        {
            if (itemTag == null)
                return 0;
            if (itemTag == "SKYBLOCK_COIN")
                return count;
            var response = await GetFromApi<CurrentPrice>($"/api/item/price/{itemTag}/current?count={count}");
            if (response?.Available < count)
                return 20_000_000_000;
            return response.Buy;
        }

        private async Task<T> GetFromApi<T>(string path) where T : class
        {
            var baseUrl = config["API_BASE_URL"];
            if (baseUrl == "https://sky.coflnet.com")
                await Task.Delay(500); // avoid rate limit
            var manual = await Download($"{baseUrl}{path}");
            var response = JsonConvert.DeserializeObject<T>(manual);
            if (response == default(T))
                logger.LogWarning($"Got empty response from {path}");
            return response;
        }

        // Only the background updater calls PlayerState. Keep serving the last good snapshot during an outage.
        private async Task<List<Models.KatUpgradeCost>> RefreshPrices()
        {
            var recipes = await Packaged();
            if (items == null || string.IsNullOrWhiteSpace(config["PLAYERSTATE_BASE_URL"]))
                return recipes;
            try
            {
                using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(5));
                var json = await client.GetStringAsync($"{config["PLAYERSTATE_BASE_URL"].TrimEnd('/')}/MenuSample/kat", timeout.Token);
                var prices = JsonConvert.DeserializeObject<List<ObservedPrice>>(json);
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

        internal static void ApplyPrices(List<Models.KatUpgradeCost> recipes, List<ObservedPrice> prices,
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

        private static async Task<List<Models.KatUpgradeCost>> Packaged() =>
            JsonConvert.DeserializeObject<List<Models.KatUpgradeCost>>(await File.ReadAllTextAsync("Data/KatUpgrade.json"));

        public async Task<IEnumerable<Models.KatUpgradeCost>> GetKatUpgradeCosts() => current ?? await Packaged();
    }
}
