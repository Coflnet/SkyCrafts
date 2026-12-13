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

        private async Task CalculateKatFlips(List<KatUpgradeResult> result, Models.KatUpgradeCost item)
        {
            var rarity = item.BaseRarity;
            var upgradedRarity = (Api.Client.Model.Tier)((int)rarity + 1);
            var auctionsTask = GetActiveBins(item.ItemTag, rarity);
            var higherAuctions = await GetActiveBins(item.ItemTag, upgradedRarity);
            var auctions = await auctionsTask;
            if (auctions.Count == 0 || higherAuctions.Count == 0)
                return;
            var lbin = higherAuctions.First();
            var materialCost = await MaterialCost(item.Material, item.Amount);
            if (item.Material2 != null)
                materialCost += await MaterialCost(item.Material2, item.Amount2);
            if (item.Material3 != null)
                materialCost += await MaterialCost(item.Material3, item.Amount3);
            if (item.Material4 != null)
                materialCost += await MaterialCost(item.Material4, item.Amount4);
            foreach (var auction in auctions)
            {
                var singleResult = SingleResult(item, auction, lbin, materialCost);
                if (singleResult != null)
                    result.Add(singleResult);
            }
        }

        private static KatUpgradeResult SingleResult(Models.KatUpgradeCost item, Api.Client.Model.SaveAuction auction, Api.Client.Model.SaveAuction lbin, double materialCost)
        {
            var level = (float)int.Parse(Regex.Replace(auction.ItemName.Substring(0, 10), "[^0-9]", ""));
            var upgradeCost = item.Cost * (1 - level * 0.003);
            var profit = lbin.StartingBid - auction.StartingBid - upgradeCost - materialCost;
            return new KatUpgradeResult()
            {
                OriginAuction = auction.Uuid,
                CoreData = item,
                MaterialCost = materialCost,
                UpgradeCost = upgradeCost,
                Profit = profit,
                TargetRarity = (Api.Client.Model.Tier)lbin.Tier,
                ReferenceAuction = lbin.Uuid,
                PurchaseCost = auction.StartingBid,
                OriginAuctionName = auction.ItemName
            };
        }

        private async Task<List<Api.Client.Model.SaveAuction>> GetActiveBins(string itemTag, Api.Client.Model.Tier rarity)
        {
            return await GetFromApi<List<Api.Client.Model.SaveAuction>>($"/api/auctions/tag/{itemTag}/active/bin?Rarity={rarity}");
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
            var manual = await client.GetStringAsync($"{baseUrl}{path}");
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
