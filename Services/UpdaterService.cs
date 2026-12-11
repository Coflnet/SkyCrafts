using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Crafts.Models;
using Coflnet.Sky.Crafts.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace Coflnet.Sky.Crafts.Services
{
    public partial class UpdaterService : BackgroundService
    {
        private CraftingRecipeService craftingRecipeService;
        private CalculatorService calculatorService;
        private RequirementService skillService;
        private KatUpgradeService katService;
        private PriceDropService priceDropService;
        private ForgeCraftService forgeCraftService;
        private NpcBuyService npcBuyService;
        private Api.Client.Api.IPricesApi pricesApi;
        private ILogger<UpdaterService> logger;
        // Startup workers publish crafts in parallel while API requests read the cache.
        public readonly ConcurrentDictionary<string, ProfitableCraft> Crafts = new();
        public HashSet<string> BazaarItems = new();
        private IConfiguration config;
        public volatile bool IteratedAll = false;
        // replaced by reference on refresh, never mutated in place, so concurrent readers see a consistent snapshot
        public volatile Dictionary<string, ItemData> Recipes = new Dictionary<string, ItemData>();
        private readonly DiscoveredRecipeService discoveredRecipes;
        private static readonly TimeSpan DiscoveredRefreshInterval = TimeSpan.FromMinutes(45);
        private static readonly TimeSpan DiscoveredRetryInterval = TimeSpan.FromMinutes(2);
        private bool lastDiscoveredRefreshFailed;
        /// <summary>A discovered craft costing less than this share of its sell value is treated as forged data.</summary>
        internal const double ImplausibleCostShare = 0.1;
        Prometheus.Counter profitableFound = Prometheus.Metrics.CreateCounter("sky_craft_profitable", "How many profitable items were found");

        public UpdaterService(CraftingRecipeService craftingRecipeService,
                    CalculatorService calculatorService,
                    ILogger<UpdaterService> logger,
                    KatUpgradeService katService, IConfiguration config, Api.Client.Api.IPricesApi pricesApi, ForgeCraftService forgeCraftService,
                    RequirementService skillService, PriceDropService priceDropService, NpcBuyService npcBuyService,
                    DiscoveredRecipeService discoveredRecipes = null)
        {
            this.discoveredRecipes = discoveredRecipes;
            this.craftingRecipeService = craftingRecipeService;
            this.calculatorService = calculatorService;
            this.logger = logger;
            this.katService = katService;
            this.config = config;
            this.pricesApi = pricesApi;
            this.forgeCraftService = forgeCraftService;
            this.skillService = skillService;
            this.priceDropService = priceDropService;
            this.npcBuyService = npcBuyService;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            AddRecipes();
            var getBazaarItemsTask = GetBazaarItems();
            var craftable = craftingRecipeService.CraftAbleItems().ToList();
            craftable.AddRange(await craftingRecipeService.LoadExtraCraftable());
            var neuCraftable = craftable;
            neuItemTags = craftingRecipeService.NeuItemTags();
            craftable = await CombineWithDiscovered(neuCraftable, stoppingToken);
            await getBazaarItemsTask;
            var i = 0;
            var lastDiscoveredRefresh = DateTime.UtcNow;
            while (!stoppingToken.IsCancellationRequested)
            {
                var interval = lastDiscoveredRefreshFailed ? DiscoveredRetryInterval : DiscoveredRefreshInterval;
                if (DateTime.UtcNow - lastDiscoveredRefresh > interval)
                {
                    lastDiscoveredRefresh = DateTime.UtcNow;
                    craftable = await CombineWithDiscovered(neuCraftable, stoppingToken);
                }
                await katService.Update();
                calculatorService.ResetPriceCaches(); // price against fresh order books each pass
                await IterateAll(craftable, stoppingToken);
                try
                {
                    await forgeCraftService.Update(Crafts, craftable);
                    if (i++ % 20 == 0)
                    {
                        await priceDropService.UpdateAll(Crafts);
                        logger.LogInformation("Updated price drops");
                        await npcBuyService.UpdatePrices();
                    }
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Failed to update forge flips");
                }
            }
        }

        /// <summary>Every NEU item id, recipe or not (see <see cref="NeuCatalog.Knows"/>); set once before the first combine.</summary>
        private ISet<string> neuItemTags;

        /// <summary>
        /// Adds recipes players discovered for items NEU does not know and publishes the lookup by reference.
        /// A failing refresh keeps the last good discovered data (see <see cref="DiscoveredRecipeService.RefreshAsync"/>).
        /// </summary>
        internal async Task<List<ItemData>> CombineWithDiscovered(List<ItemData> neuCraftable, CancellationToken token = default)
        {
            if (discoveredRecipes != null)
                lastDiscoveredRefreshFailed = !await discoveredRecipes.RefreshAsync(new NeuCatalog(neuCraftable, neuItemTags ?? new HashSet<string>()), token);
            var combined = DiscoveredRecipeService.Merge(neuCraftable, discoveredRecipes?.Current ?? []);
            Recipes = combined.GroupBy(c => c.internalname).Select(g => g.First()).ToDictionary(c => c.internalname, c => c);
            RemoveStaleDiscoveredCrafts(Recipes);
            logger.LogInformation("Loaded {Total} craftable items, {Discovered} only known from player discoveries",
                combined.Count, combined.Count - neuCraftable.Count);
            return combined;
        }

        /// <summary>Drops cached crafts of discovered recipes that vanished or are covered by NEU now.</summary>
        internal void RemoveStaleDiscoveredCrafts(IReadOnlyDictionary<string, ItemData> recipes)
        {
            var stale = Crafts.Where(c => c.Value.Source == DiscoveredRecipeService.SourceName)
                .Where(c => !recipes.TryGetValue(c.Key, out var data) || data.Source != DiscoveredRecipeService.SourceName)
                .Select(c => c.Key).ToList();
            foreach (var tag in stale)
                Crafts.TryRemove(tag, out _);
        }

        /// <summary>Forged uploads tend to make an item nearly free, such crafts are not shown. Expects the sell price after the median cap, an inflated first-day price must not hide a genuine new item.</summary>
        internal static bool IsImplausibleDiscovered(ItemData item, ProfitableCraft result)
        {
            return item.Source == DiscoveredRecipeService.SourceName
                && result.SellPrice > 0 && result.CraftCost < result.SellPrice * ImplausibleCostShare;
        }

        private void AddRecipes()
        {
            AddRecipe("NIBBLE_CHOCOLATE_STICK",
                new Ingredient()
                {
                    Count = 250_000_000,
                    ItemId = "SKYBLOCK_CHOCOLATE"
                });
            AddRecipe("SMOOTH_CHOCOLATE_BAR",
                new Ingredient()
                {
                    Count = 250_000_000,
                    ItemId = "SKYBLOCK_CHOCOLATE"
                }, "NIBBLE_CHOCOLATE_STICK");
            AddRecipe("RICH_CHOCOLATE_CHUNK",
                new Ingredient()
                {
                    Count = 2_000_000_000,
                    ItemId = "SKYBLOCK_CHOCOLATE"
                }, "SMOOTH_CHOCOLATE_BAR");
            AddRecipe("GANACHE_CHOCOLATE_SLAB",
                new Ingredient()
                {
                    Count = 3_000_000_000,
                    ItemId = "SKYBLOCK_CHOCOLATE"
                }, "RICH_CHOCOLATE_CHUNK");
            AddRecipe("PRESTIGE_CHOCOLATE_REALM",
                new Ingredient()
                {
                    Count = 4_500_000_000,
                    ItemId = "SKYBLOCK_CHOCOLATE"
                }, "GANACHE_CHOCOLATE_SLAB");
        }

        private void AddRecipe(string tag, params Ingredient[] ingredients)
        {
            foreach (var item in ingredients)
            {
                if (item.Count == 0)
                    item.Count = 1;
                if (item.Cost == 0)
                    item.Cost = 1;
            }
            Crafts[tag] = new ProfitableCraft()
            {
                ItemId = tag,
                ItemName = tag,
                CraftCost = 1,
                Unobtainable = true, // This seeded recipe has no calculated ingredient cost yet.
                SellPrice = 1,
                Ingredients = ingredients
            };
        }

        private async Task GetBazaarItems()
        {
            var fullUrl = config["API_BASE_URL"] + "/api/items/bazaar/tags";
            for (int i = 0; i < 5; i++)
                try
                {
                    var client = new HttpClient();
                    var data = await client.GetStringAsync(fullUrl);
                    BazaarItems = JsonConvert.DeserializeObject<HashSet<string>>(data);
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Failed to retrieve bazaar items from " + fullUrl);
                    if (i >= 4)
                        throw;
                }
        }

        private async Task IterateAll(List<ItemData> craftable, CancellationToken stoppingToken)
        {
            var options = new ParallelOptions()
            {
                MaxDegreeOfParallelism = IteratedAll ? 1 : 3,
                CancellationToken = stoppingToken
            };
            var lookup = craftable.GroupBy(c => c.internalname).Select(c => c.First()).ToDictionary(c => c.internalname);
            await Parallel.ForEachAsync(craftable, options,
            async (item, token) =>
            {
                if (stoppingToken.IsCancellationRequested)
                    return;
                if (item.internalname.Contains("GENERATOR"))
                    return; //skip minions
                if (item.internalname.Contains(";") && item.displayname != "§fEnchanted Book")
                    return; // skip level items (potions, pets)
                            // if (item.internalname.Contains("-"))
                            //    return; // skip minecraft type items (STEP-3, STAINED_GLASS-14 etc)
                if (item.internalname.EndsWith("_SACK"))
                    return; // not sellable
                if (item.internalname.EndsWith("POTION"))
                    return; // too different
                try
                {
                    var result = await calculatorService.GetCreaftingCost(item, lookup, BazaarItems);
                    var tag = result.ItemId;

                    if (!double.IsFinite(result.CraftCost) || !double.IsFinite(result.SellPrice))
                        return; // NaN/Infinity can not be serialized
                    if (result.Type == EnchantBookRecipes.AnvilType && result.Unobtainable)
                        return; // anvil book built from books nobody can obtain, cost would be a sentinel
                    await TryAddmedianAndVolume(result, tag);
                    if (IsImplausibleDiscovered(item, result))
                    {
                        logger.LogWarning("Dropping discovered craft {Tag}, cost {Cost} is implausibly below (capped) sell value {Sell}", tag, result.CraftCost, result.SellPrice);
                        Crafts.TryRemove(tag, out _);
                        return;
                    }
                    Crafts[tag] = result;
                    await skillService.AssignRequirements(item, result, Crafts);
                    if (result.CraftCost < result.SellPrice)
                    {
                        profitableFound.Inc();
                        if (result.CraftCost < result.SellPrice * 0.5)
                            logger.LogInformation("double " + result.ItemId);
                    }
                    if (IteratedAll)
                        await Task.Delay(50);
                }
                catch (Exception e)
                {
                    if (e.Message.Contains("Too Many Requests"))
                        logger.LogInformation("sent to many requests");
                    else
                        logger.LogError(e, "updating item " + item.internalname);
                    await Task.Delay(TimeSpan.FromSeconds(10));
                }
            });
            if (!IteratedAll)
                Console.WriteLine("Finished first iteration, am now ready");
            IteratedAll = true;
            await Task.Delay(TimeSpan.FromSeconds(10));
        }



        private async Task TryAddmedianAndVolume(ProfitableCraft result, string tag)
        {
            if (tag.Contains("-"))
                return; // skip minecraft type items (STEP-3, STAINED_GLASS-14 etc)
            if (tag.Contains(":"))
            {
                if (!IteratedAll)
                    return; // not relevant on first iteration
                tag = tag.Split(":").First();
            }
            if ((!Crafts.TryGetValue(tag, out ProfitableCraft existing) || existing.CraftCost != result.CraftCost || IteratedAll && result.Median == 0)
                && result.CraftCost < int.MaxValue && result.Type != EnchantBookRecipes.AnvilType)
            {
                // update volume and median
                try
                {

                    var prices = await pricesApi.ApiItemPriceItemTagGetAsync(tag, new Dictionary<string, string>() { { "Clean", "true" } });
                    if (prices != null)
                    {
                        if(prices.Median == 0)
                        {
                            prices = await pricesApi.ApiItemPriceItemTagGetAsync(tag);
                            logger.LogInformation($"Used unclean price data for {tag} at price {prices.Median} because clean data had no median");
                            prices.Median /= 2; // guess where the median would be
                        }
                        result.Volume = prices.Volume;
                        result.Median = prices.Median;
                        result.SellPrice = Math.Min(result.SellPrice, prices.Median * 11 / 10 + 100_000);
                        result.SellPrice = Math.Min(result.SellPrice, result.CraftCost * (result.Volume +1)); // probably long time manipulated if several times larger than craft cost
                        logger.LogInformation("Updated price data for " + tag + " " + result.Volume + " " + result.Median);
                    }
                    else
                    {
                        logger.LogInformation("No price data for " + tag);
                    }
                }
                catch (System.Exception)
                {
                    Console.WriteLine(JsonConvert.SerializeObject(result));
                    throw;
                }
            }
        }

        internal ItemData GetRecipe(string itemTag)
        {
            return Recipes.GetValueOrDefault(itemTag);
        }
    }
}
