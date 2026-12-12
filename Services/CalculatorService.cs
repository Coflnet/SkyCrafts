using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Text.Json;
using System.Threading.Tasks;
using Coflnet.Sky.Bazaar.Client.Api;
using Coflnet.Sky.Bazaar.Flipper.Client.Api;
using Coflnet.Sky.Crafts.Models;
using Coflnet.Sky.PlayerState.Client.Api;
using Microsoft.Extensions.Configuration;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("SkyCrafts.Tests")]

namespace Coflnet.Sky.Crafts.Services
{
    public class CalculatorService
    {
        private static readonly HttpClient client = new HttpClient();
        private static readonly IReadOnlyDictionary<string, double> HardcodedSourceCosts = new Dictionary<string, double>(StringComparer.Ordinal)
        {
            // Hypixel exposes the Cheap Tuxedo as a 3m set in the UI, so each of the three pieces
            // needs a fixed 1m source cost until the per-piece pricing is available automatically.
            ["CHEAP_TUXEDO_BOOTS"] = 1_000_000,
            ["CHEAP_TUXEDO_CHESTPLATE"] = 1_000_000,
            ["CHEAP_TUXEDO_LEGGINGS"] = 1_000_000,
        };
        /// <summary>
        /// Conversions the item repo has no recipe for, so ingredients that can only be obtained this way
        /// are priced by their input instead of the unmet-supply fallback.
        /// </summary>
        private static readonly IReadOnlyDictionary<string, ItemData> ManualConversions = new Dictionary<string, ItemData>(StringComparer.Ordinal)
        {
            // Feeding one Tasty Cat Food to the Siamese Lynxes yields one (non auctionable) Pre-Digestion Fish
            ["PRE_DIGESTION_FISH"] = new ItemData
            {
                internalname = "PRE_DIGESTION_FISH",
                displayname = "Pre-Digestion Fish",
                recipe = new Recipe { A1 = "DEAD_CAT_FOOD:1", count = 1 }
            },
        };
        /// <summary>
        /// Fallback per-restock npc stock used when the shop stock is unknown. Most npc shops cap the
        /// obtainable amount, so a large craft can not source unlimited base materials at npc prices.
        /// </summary>
        public const int DefaultNpcStock = 640;
        /// <summary>Ingredient/craft Type markers used for the SKYBLOCK_BIT/COPPER/MOTE pseudo-currencies.</summary>
        private static readonly HashSet<string> CurrencyIngredientTypes = new(StringComparer.Ordinal) { "bits", "copper", "mote" };
        /// <summary>Hours of insta-sell volume assumed to fill a buy order in reasonable time.</summary>
        private const double BuyOrderFillHours = 0.5;
        /// <summary>
        /// Coins added on top of the current top buy order price to actually place a competitive order:
        /// you must sit just above the existing top order to have any chance of it filling.
        /// </summary>
        private const double BuyOrderOutbidCoins = 0.2;
        /// <summary>
        /// Multiplier applied on top of the outbid price to account for the buy order being time-gated -
        /// it fills over ~<see cref="BuyOrderFillHours"/> hours, tying up capital and risking the price
        /// moving before it fills, so its effective cost carries a premium over an instant purchase.
        /// </summary>
        private const double BuyOrderTimeGateMarkup = 1.20;

        /// <summary>Fallback coinsPerBit used when the live booster-cookie bazaar lookup fails (see Options.CoinsPerBit).</summary>
        private const double DefaultCoinsPerBit = 2000;
        /// <summary>Fallback coinsPerCopper used when the live sky-bazaar-flipper lookup fails (see Options.CoinsPerCopper).</summary>
        private const double DefaultCoinsPerCopper = 2000;
        /// <summary>Base bits granted by consuming a single Booster Cookie (before the Bits Multiplier).</summary>
        private const double BoosterCookieBaseBits = 4800;
        /// <summary>Bits Multiplier at fame rank "Settler" (2nd stage) - most bits are created here.</summary>
        private const double RepresentativeBitsMultiplier = 1.1;
        /// <summary>Representative bits produced by one Booster Cookie, assuming the 2nd-stage Bits Multiplier.</summary>
        private const double BitsPerBoosterCookie = BoosterCookieBaseBits * RepresentativeBitsMultiplier; // 5280
        /// <summary>Bazaar item tag for Booster Cookie, the item consumed to create bits.</summary>
        private const string BoosterCookieTag = "BOOSTER_COOKIE";

        private IConfiguration config;
        private IItemsApi playerItemsApi;
        private IBazaarApi bazaarApi;
        private IOrderBookApi orderBookApi;
        private IBazaarFlipperApi bazaarFlipperApi;
        private readonly TopBuyOrderAverage topBuyOrderAverage;
        private Dictionary<string, double> npcCosts;
        private Dictionary<string, int> npcStock;
        // The whole bazaar (summary prices + full order books) is pulled in two batch calls per pass
        // and shared across every item and recursion level, so pricing is just dictionary lookups.
        private readonly object bazaarBatchLock = new();
        private Task<BazaarBatch> bazaarBatchTask;
        private readonly object cleanPricesLock = new();
        private Task<Dictionary<string, long>> cleanPricesTask;
        private readonly ConcurrentDictionary<(string tag, long quantity), Task<PriceResponse>> ahPriceCache = new();
        // Shared realistic-craft memo for the current pricing pass: every item in one pass prices
        // against the same frozen bazaar batch / CoinsPerBit / CoinsPerCopper, so a given (tag,
        // quantity) has an identical cost for every item - safe to reuse across items, not across
        // passes (cleared in ResetPriceCaches). ConcurrentDictionary because both the pass itself
        // (Parallel.ForEachAsync) and PriceIngredientsAsync (Task.WhenAll) recompute concurrently.
        private readonly ConcurrentDictionary<(string, long), Obtainment> craftCostMemo = new();
        // The bit/copper live rates are fetched once per pricing pass (like the bazaar batch) and shared.
        private readonly object coinsPerBitLock = new();
        private Task<double> coinsPerBitTask;
        private readonly object coinsPerCopperLock = new();
        private Task<double> coinsPerCopperTask;
        private bool loggedCoinsPerBitFallback;
        private bool loggedCoinsPerCopperFallback;

        public CalculatorService(IConfiguration config, IItemsApi playerItemsApi, IBazaarApi bazaarApi = null, IOrderBookApi orderBookApi = null,
            IBazaarFlipperApi bazaarFlipperApi = null, TopBuyOrderAverage topBuyOrderAverage = null)
        {
            this.topBuyOrderAverage = topBuyOrderAverage ?? new TopBuyOrderAverage();
            this.config = config;
            this.playerItemsApi = playerItemsApi;
            this.bazaarApi = bazaarApi;
            this.orderBookApi = orderBookApi;
            this.bazaarFlipperApi = bazaarFlipperApi;
        }

        /// <summary>
        /// Drops the cached market snapshots so the next iteration prices against fresh order books.
        /// Npc costs are intentionally kept (they change rarely).
        /// </summary>
        public void ResetPriceCaches()
        {
            lock (bazaarBatchLock)
                bazaarBatchTask = null;
            lock (cleanPricesLock)
                cleanPricesTask = null;
            lock (coinsPerBitLock)
                coinsPerBitTask = null;
            lock (coinsPerCopperLock)
                coinsPerCopperTask = null;
            ahPriceCache.Clear();
            craftCostMemo.Clear();
        }

        /// <summary>Returns the shared coinsPerBit rate for this pass, fetching it once on first use.</summary>
        internal Task<double> GetCoinsPerBitAsync(HashSet<string> bazaarItems)
        {
            if (coinsPerBitTask != null)
                return coinsPerBitTask;
            lock (coinsPerBitLock)
                coinsPerBitTask ??= FetchCoinsPerBitAsync(bazaarItems);
            return coinsPerBitTask;
        }

        private async Task<double> FetchCoinsPerBitAsync(HashSet<string> bazaarItems)
        {
            try
            {
                // Reuse the already-fetched bazaar batch (no second bazaar fetch) for the buy price.
                // Bits are created by consuming Booster Cookies, so the coin value of one bit is the
                // live acquisition cost of a Booster Cookie divided by the bits it yields.
                var batch = await GetBazaarBatchAsync(bazaarItems);
                if (!batch.Prices.TryGetValue(BoosterCookieTag, out var price) || price.BuyPrice <= 0)
                    throw new InvalidOperationException("No booster cookie bazaar price resolved");
                return price.BuyPrice / BitsPerBoosterCookie;
            }
            catch (Exception e)
            {
                if (!loggedCoinsPerBitFallback)
                {
                    loggedCoinsPerBitFallback = true;
                    Console.WriteLine($"Falling back to default coinsPerBit ({DefaultCoinsPerBit}): {e.Message}");
                }
                return DefaultCoinsPerBit;
            }
        }

        /// <summary>Returns the shared coinsPerCopper rate for this pass, fetching it once on first use.</summary>
        internal Task<double> GetCoinsPerCopperAsync()
        {
            if (coinsPerCopperTask != null)
                return coinsPerCopperTask;
            lock (coinsPerCopperLock)
                coinsPerCopperTask ??= FetchCoinsPerCopperAsync();
            return coinsPerCopperTask;
        }

        private async Task<double> FetchCoinsPerCopperAsync()
        {
            try
            {
                if (bazaarFlipperApi == null)
                    throw new InvalidOperationException("No IBazaarFlipperApi configured");
                var flips = await bazaarFlipperApi.CopperGetAsync();
                // coinsPerCopper = cheapest acquisition cost of one copper = MIN over flips of
                // (buyPrice+analyzeCost)/copperYield = 1/MAX(CopperPerCoin).
                var bestCopperPerCoin = 0d;
                foreach (var flip in flips ?? new List<Bazaar.Flipper.Client.Model.CopperFlip>())
                {
                    if (flip.CopperPerCoin > bestCopperPerCoin)
                        bestCopperPerCoin = flip.CopperPerCoin;
                }
                if (bestCopperPerCoin <= 0)
                    throw new InvalidOperationException("No copper flip resolved to a usable rate");
                return 1.0 / bestCopperPerCoin;
            }
            catch (Exception e)
            {
                if (!loggedCoinsPerCopperFallback)
                {
                    loggedCoinsPerCopperFallback = true;
                    Console.WriteLine($"Falling back to default coinsPerCopper ({DefaultCoinsPerCopper}): {e.Message}");
                }
                return DefaultCoinsPerCopper;
            }
        }

        /// <summary>A single batch snapshot of the bazaar shared across an entire pricing pass.</summary>
        private sealed record BazaarBatch(
            Dictionary<string, Bazaar.Client.Model.OrderBook> Books,
            Dictionary<string, Bazaar.Client.Model.ItemPrice> Prices,
            Dictionary<string, double> AverageTopBuyOrders);

        public async Task<Dictionary<string, double>> GetNpcCosts()
        {
            if (npcCosts != null)
                return npcCosts;
            var allItems = await playerItemsApi.ApiItemsNpccostGetAsync();
            var costs = new Dictionary<string, double>();
            var stock = new Dictionary<string, int>();
            foreach (var item in allItems)
            {
                if (item.Costs == null || !item.Costs.ContainsKey("Coins") || item.Costs.Count != 1)
                    continue; // only consider pure coin costs
                if (item.ResultCount <= 0)
                    continue;
                var perUnitCost = (double)item.Costs["Coins"] / item.ResultCount;
                if (!costs.TryGetValue(item.ItemTag, out var existing) || perUnitCost < existing)
                {
                    costs[item.ItemTag] = perUnitCost;
                    stock[item.ItemTag] = item.Stock;
                }
            }
            foreach (var sourceCost in HardcodedSourceCosts)
            {
                if (!costs.TryGetValue(sourceCost.Key, out var existing) || sourceCost.Value < existing)
                    costs[sourceCost.Key] = sourceCost.Value;
            }
            npcStock = stock;
            npcCosts = costs;
            return npcCosts;
        }

        // A clean per-unit estimate is enough to value an output. Purchases still need live listing depth.
        internal async Task<double> GetOutputSellPrice(string tag, HashSet<string> bazaarItems)
        {
            if (bazaarItems.Contains(tag))
                return (await GetPriceFor(tag, 1)).BuyPrice - 0.1;
            var baseUrl = config?["SNIPER_BASE_URL"];
            if (!string.IsNullOrWhiteSpace(baseUrl))
            {
                Task<Dictionary<string, long>> batch;
                lock (cleanPricesLock)
                    batch = cleanPricesTask ??= LoadCleanPrices(baseUrl);
                var prices = await batch;
                if (prices.TryGetValue(tag, out var unitPrice) && unitPrice > 0)
                    return unitPrice * 0.98;
            }
            return (await GetPriceFor(tag, 1)).SellPrice;
        }

        protected virtual async Task<Dictionary<string, long>> LoadCleanPrices(string baseUrl)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                return await client.GetFromJsonAsync<Dictionary<string, long>>(
                    baseUrl.TrimEnd('/') + "/api/sniper/prices/clean", timeout.Token) ?? new();
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
            {
                Console.WriteLine($"Clean price batch unavailable for this pricing pass: {ex.Message}");
                return new();
            }
        }

        public async Task<ProfitableCraft> GetCreaftingCost(ItemData item, Dictionary<string, ItemData> lookup, HashSet<string> bazaarItems)
        {
            var candidates = EnumerateRecipeCandidates(item).ToList();
            var sellPriceTask = GetOutputSellPrice(item.internalname, bazaarItems);
            var market = new MarketSource(this, bazaarItems);
            var recipeSource = new RecipeSource(this, lookup, item.internalname);
            var options = new RealisticCraft.Options();
            var coinsPerBitTask = GetCoinsPerBitAsync(bazaarItems);
            var coinsPerCopperTask = GetCoinsPerCopperAsync();
            await Task.WhenAll(coinsPerBitTask, coinsPerCopperTask);
            options.CoinsPerBit = coinsPerBitTask.Result;
            options.CoinsPerCopper = coinsPerCopperTask.Result;
            var result = new ProfitableCraft();
            result.ItemId = item.internalname;
            result.ItemName = item.displayname;
            result.Source = item.Source;

            if (candidates.Count == 0)
            {
                // No recipe at all: match the previous NeedCount()-empty behavior (zero-cost craft, no
                // ingredients, recipe type resolved from the raw item data).
                var emptyIngredients = new List<Ingredient>();
                result.Ingredients = emptyIngredients;
                result.CraftCost = 0;
                result.BuyOrderCraftCost = 0;
                result.SellPrice = await sellPriceTask;
                result.Type = ResolveCraftType(item.recipes?.FirstOrDefault()?.type, emptyIngredients);
                return result;
            }

            // Price every candidate recipe (there are only ever a handful per item) and keep the one
            // with the lowest per-unit cost - this is what lets the engine prefer e.g. GOLD_INGOT over
            // GOLD_BLOCK for ENCHANTED_GOLD instead of blindly taking the structurally-first recipe.
            (List<Ingredient> ingredients, long yield, string recipeType) chosen = default;
            var chosenPerUnitCost = double.PositiveInfinity;
            var chosenForgeTimeCost = 0d;
            foreach (var candidate in candidates)
            {
                var totalCost = await PriceIngredientsAsync(candidate.ingredients, market, recipeSource, options, craftCostMemo);
                // The top-level item is not priced through ObtainAsync, so its own forge step needs the
                // forge-time premium added here (ingredients already carry theirs).
                var ownForgeTimeCost = candidate.recipeType == "forge"
                    ? options.ForgeStepPremium(ForgeRequirementLookup.GetHotmTier(item) ?? 0, (item.recipes?.FirstOrDefault()?.duration ?? 0) / 3600.0) : 0;
                var forgeTimeCost = ownForgeTimeCost + candidate.ingredients.Sum(i => i.ForgeTimeCost);
                var yield = Math.Max(1, candidate.yield);
                var perUnitCost = (totalCost + ownForgeTimeCost) / yield;
                if (perUnitCost < chosenPerUnitCost)
                {
                    chosenPerUnitCost = perUnitCost;
                    chosenForgeTimeCost = forgeTimeCost / yield;
                    chosen = candidate;
                }
            }

            result.CraftCost = chosenPerUnitCost;
            result.BuyOrderCraftCost = chosenPerUnitCost;
            result.ForgeTimeCost = chosenForgeTimeCost;
            result.Ingredients = chosen.ingredients;
            result.Unobtainable = !double.IsFinite(chosenPerUnitCost) || chosen.ingredients.Any(i => i.Unobtainable);
            result.SellPrice = await sellPriceTask;
            result.Type = ResolveCraftType(chosen.recipeType, chosen.ingredients);
            return result;
        }

        public async Task<CraftAcquisitionPlan> GetAcquisitionPlanAsync(string itemTag, long quantity,
            Dictionary<string, ItemData> lookup, HashSet<string> bazaarItems, bool forceCraft)
        {
            var market = new MarketSource(this, bazaarItems);
            var recipes = new RecipeSource(this, lookup, itemTag);
            var options = new RealisticCraft.Options { BuildPlan = true };
            var coinsPerBitTask = GetCoinsPerBitAsync(bazaarItems);
            var coinsPerCopperTask = GetCoinsPerCopperAsync();
            await Task.WhenAll(coinsPerBitTask, coinsPerCopperTask);
            options.CoinsPerBit = coinsPerBitTask.Result;
            options.CoinsPerCopper = coinsPerCopperTask.Result;
            var result = forceCraft
                ? await RealisticCraft.ObtainCraftAsync(itemTag, quantity, market, recipes, options)
                : await RealisticCraft.ObtainAsync(itemTag, quantity, market, recipes, options);
            return result.Plan;
        }

        /// <summary>
        /// Prices every ingredient in one candidate recipe via the realistic craft engine, mutating each
        /// ingredient's Cost/BuyOrderCost/CraftCost/Type in place exactly as the top-level craft cost did
        /// inline before candidates existed, and returns the summed ingredient cost for the batch.
        /// </summary>
        internal static async Task<double> PriceIngredientsAsync(List<Ingredient> ingredients, IMarketSource market, IRecipeSource recipeSource, RealisticCraft.Options options, IDictionary<(string, long), Obtainment> memo)
        {
            // Obtain each direct ingredient realistically. This recurses into sub-crafts using the true
            // quantities needed for one batch of this recipe, so npc stock and bazaar volume limits are
            // respected even for base materials that are only cheap in small amounts.
            var obtainments = await RealisticCraft.ObtainAllAsync(
                ingredients.Select(ingredient => (ingredient.ItemId, ingredient.Count)).ToList(), market, recipeSource, options);
            for (var index = 0; index < ingredients.Count; index++)
            {
                var ingredient = ingredients[index];
                if (ingredient.ItemId == "SKYBLOCK_COIN")
                {
                    ingredient.Cost = ingredient.Count;
                    ingredient.BuyOrderCost = ingredient.Count;
                    continue;
                }
                var obtainment = obtainments[index];
                ingredient.ForgeDuration = obtainment.ForgeDuration;
                ingredient.ForgeTimeCost = obtainment.ForgeTimeCost;
                ingredient.Cost = obtainment.Cost;
                ingredient.Unobtainable = !obtainment.Enough;
                // The genuine cost of buying this ingredient outright, so downstream can show how much
                // crafting it saved vs. the buy alternative. Falls back to Cost when there is no viable
                // buy alternative (obtainment.BuyCost == 0), so a bought ingredient still reports
                // BuyOrderCost == Cost and yields zero apparent savings.
                ingredient.BuyOrderCost = obtainment.BuyCost > 0 ? obtainment.BuyCost : obtainment.Cost;
                ingredient.CraftCost = obtainment.Method == "craft" ? obtainment.Cost : 0;
                ingredient.Type = obtainment.Method == "buy" ? null : obtainment.Method; // "craft" / "npc" / "bits" / "copper" / "mote" / null(=bought)

                // Quantity-aware buy-order/insta-buy split for frontend tooltips ("place a buy
                // order for X units, insta-buy the remaining Z units"). Fetched directly rather than
                // threaded through Obtainment/SmartBuyer.Cost so those stay unchanged for existing
                // callers; GetBuyTranchesAsync is cheap to call repeatedly (its underlying bazaar batch
                // is cached per pricing pass, see IMarketSource.GetBuyTranchesAsync's doc comment).
                var tranches = await market.GetBuyTranchesAsync(ingredient.ItemId, ingredient.Count, Array.Empty<PriceTranche>());
                var (npcCapacity, npcUnitPrice, orderCapacity, orderUnitPrice, instaCapacity, instaUnitPrice) = SmartBuyer.SummarizeTranches(tranches ?? Array.Empty<PriceTranche>());
                ingredient.NpcCapacity = npcCapacity;
                ingredient.NpcUnitPrice = npcUnitPrice;
                ingredient.BuyOrderCapacity = orderCapacity;
                ingredient.BuyOrderUnitPrice = orderUnitPrice;
                ingredient.InstaBuyCapacity = instaCapacity;
                ingredient.InstaBuyUnitPrice = instaUnitPrice;
            }
            return ingredients.Sum(i => i.Cost);
        }

        /// <summary>
        /// Mirrors <see cref="ItemData.GetIngredients"/>'s recipe-selection rules, but generalizes the
        /// pure-crafting case to yield EVERY crafting recipe (instead of collapsing to one via
        /// <see cref="ItemData.BestRecipe"/>), so the realistic cost engine can compare all of them and
        /// pick the cheapest. Forge/npc_shop/carpentry/malik and legacy single-recipe items still yield
        /// exactly one candidate, unchanged.
        /// </summary>
        internal IEnumerable<(List<Ingredient> ingredients, long yield, string recipeType)> EnumerateRecipeCandidates(ItemData item)
        {
            // Anvil recipes (enchanted books) are an additional alternative next to any other recipe.
            var anvilRecipes = item.recipes?.Where(r => r.type == EnchantBookRecipes.AnvilType).ToList() ?? [];
            var otherRecipes = item.recipes?.Where(r => r.type != EnchantBookRecipes.AnvilType).ToList() ?? [];
            if (item.recipe != null)
            {
                var ingredients = AggregateSlots(item.recipe.GetIngredients());
                if (ingredients.Count > 0)
                    yield return (ingredients, (long)Math.Max(1, item.recipe.count), "crafting");
            }
            else if (otherRecipes.Count > 0 &&
                (otherRecipes[0].type == "forge" || otherRecipes[0].type == "npc_shop" || otherRecipes[0].type == "carpentry" || otherRecipes[0].type == "malik"))
            {
                var ingredients = AggregateSlots(otherRecipes[0].inputs);
                if (ingredients.Count > 0)
                    yield return (ingredients, (long)Math.Max(1, otherRecipes[0].count), otherRecipes[0].type);
            }
            else if (otherRecipes.Count > 0 && otherRecipes.All(r => r.type == "crafting"))
            {
                foreach (var recipe in otherRecipes)
                {
                    var ingredients = AggregateSlots(recipe.GetIngredients());
                    if (ingredients.Count > 0)
                        yield return (ingredients, (long)Math.Max(1, recipe.count), "crafting");
                }
            }
            foreach (var recipe in anvilRecipes)
            {
                var ingredients = AggregateSlots(recipe.inputs);
                if (ingredients.Count > 0)
                    yield return (ingredients, (long)Math.Max(1, recipe.count), EnchantBookRecipes.AnvilType);
            }
        }

        internal static bool IsRecursiveCraftCandidate(string recipeType) => recipeType != "npc_shop";

        /// <summary>
        /// Npc shops stay out of recursion, except the ones paid only in copper (SkyMart). Those items have no
        /// coin npc price and farming tools can't be auctioned, so the copper cost is the only way to price
        /// the Mk. II and III farming tools crafted from them.
        /// </summary>
        internal static bool IsRecursiveCraftCandidate(string recipeType, IReadOnlyCollection<Ingredient> ingredients)
            => IsRecursiveCraftCandidate(recipeType)
                || ingredients.Any(i => i.ItemId == "SKYBLOCK_COPPER")
                    && ingredients.All(i => i.ItemId == "SKYBLOCK_COPPER" || i.ItemId == "SKYBLOCK_COIN");

        /// <summary>
        /// A bit/copper/mote priced ingredient makes the whole craft non-normal (pseudo-currency priced at a
        /// representative rate, or genuinely unobtainable for motes): the parent craft is tagged with that
        /// marker (taking priority over the recipe's own type) so it falls outside CraftsController's
        /// GetProfitable ("crafting"/null) and GetProfitableNpc ("npc"/"npc_shop") filters instead of looking
        /// like a real profitable flip.
        /// </summary>
        internal static string ResolveCraftType(string recipeType, IEnumerable<Ingredient> ingredients)
        {
            var currencyIngredient = ingredients.FirstOrDefault(i => CurrencyIngredientTypes.Contains(i.Type));
            return currencyIngredient?.Type ?? recipeType;
        }

        private static double GetRecipeYield(ItemData item)
        {
            var recipeCount = (item.recipe?.count ?? 0) < 1 ? item.BestRecipe()?.count ?? 1 : item.recipe?.count ?? 1;
            if (recipeCount < 1)
                recipeCount = 1;
            return recipeCount;
        }

        /// <summary>
        /// Builds the price tranches an item can realistically be bought from: npc stock, buy orders
        /// filled by ~30 minutes of insta-sell volume, then the insta-buy order book (or the next
        /// quantity-aware slice of auction bins after <paramref name="alreadyLoaded"/>).
        /// </summary>
        internal async Task<IReadOnlyList<PriceTranche>> GetBuyTranchesAsync(string tag, HashSet<string> bazaarItems,
            long quantity, IReadOnlyList<PriceTranche> alreadyLoaded = null)
        {
            var tranches = new List<PriceTranche>();
            alreadyLoaded ??= Array.Empty<PriceTranche>();
            var variantTag = ToVariantMarketTag(tag);
            var npc = await GetNpcCosts();
            // NEU internal names encode legacy Minecraft "id:damage" variants (colored wool/dye, logs,
            // stained glass/clay, carpet, ...) with a hyphen for filesystem-safety, e.g. "INK_SACK-4" for
            // lapis lazuli. The actual npc-cost/bazaar market data still keys these by the real Hypixel tag,
            // which uses the legacy colon form ("INK_SACK:4"), so without trying that form too these items
            // never match any npc/bazaar tranche and fall through to the crude AH-sniper/20M-fallback path.
            var npcKey = npc.ContainsKey(tag) ? tag : variantTag;
            if (npc.TryGetValue(npcKey, out var npcUnitPrice) && npcUnitPrice >= 0)
            {
                var stock = npcStock != null && npcStock.TryGetValue(npcKey, out var s) && s > 0 ? s : DefaultNpcStock;
                tranches.Add(new PriceTranche(npcUnitPrice, stock, "npc"));
            }
            var bazaarTag = bazaarItems.Contains(tag) ? tag : (bazaarItems.Contains(variantTag) ? variantTag : null);
            if (orderBookApi != null && bazaarApi != null && bazaarTag != null)
            {
                var batch = await GetBazaarBatchAsync(bazaarItems);
                batch.Prices.TryGetValue(bazaarTag, out var price);
                batch.Books.TryGetValue(bazaarTag, out var book);
                // Buy order channel: a competitive buy order sits at the insta-sell price (the top buy order,
                // averaged over the last minutes so one snapshot does not decide the plan) and only
                // ~30 minutes of insta-sell volume realistically fills it before the price moves on.
                // The unit price includes outbidding the current top order by BuyOrderOutbidCoins (you
                // must sit just above it to get filled) plus the BuyOrderTimeGateMarkup premium for the
                // capital being tied up / at risk while the order fills over time instead of instantly.
                var topBuyOrder = price == null ? 0 : batch.AverageTopBuyOrders.GetValueOrDefault(bazaarTag, price.SellPrice);
                if (price != null && topBuyOrder > 0)
                {
                    var hourlyInstaSell = (long)(price.DailySellVolume / (24 / BuyOrderFillHours));
                    // A single buy order can not hold more than MaxSingleOrderQuantity units regardless of
                    // how much insta-sell volume would otherwise fill it - larger amounts need multiple
                    // sequential orders, which is priced as extra craft-step effort, not a bigger tranche.
                    var orderCapacity = Math.Min(hourlyInstaSell, RealisticCraft.MaxSingleOrderQuantity);
                    if (orderCapacity > 0)
                        tranches.Add(new PriceTranche((topBuyOrder + BuyOrderOutbidCoins) * BuyOrderTimeGateMarkup, orderCapacity, "order"));
                }
                // Everything beyond that is insta-bought, walking the standing sell offers (SmartBuyer
                // sorts cheapest first). The order book depth is a hard cap: you can not buy more than
                // is being offered, so oversized crafts correctly report unmet supply.
                if (book?.Sell != null && book.Sell.Count > 0)
                {
                    foreach (var offer in book.Sell)
                    {
                        var available = offer.Amount - offer.Filled;
                        if (available > 0 && offer.PricePerUnit > 0)
                            tranches.Add(new PriceTranche(offer.PricePerUnit, available, "insta"));
                    }
                }
                else if (price != null && price.BuyPrice > 0 && price.DailyBuyVolume > 0)
                {
                    // No order book depth in this snapshot: fall back to a single bounded insta-buy tranche.
                    tranches.Add(new PriceTranche(price.BuyPrice, price.DailyBuyVolume, "insta"));
                }
                return TakeAdditionalTranches(tranches, quantity, alreadyLoaded);
            }
            else
            {
                var staticTranches = TakeAdditionalTranches(tranches, quantity, alreadyLoaded.Where(t => t.Source != "insta").ToList());
                var loadedAhQuantity = alreadyLoaded.Where(t => t.Source == "insta").Sum(t => t.Capacity);
                var loadedAhCost = alreadyLoaded.Where(t => t.Source == "insta").Sum(t => t.UnitPrice * t.Capacity);
                var ah = await GetAhPriceAsync(tag, loadedAhQuantity + quantity);
                var additionalAvailable = ah == null ? 0 : ah.Available - loadedAhQuantity;
                var additionalCost = ah == null ? 0 : ah.BuyPrice - loadedAhCost;
                if (additionalAvailable > 0 && additionalCost > 0)
                {
                    tranches = staticTranches.ToList();
                    tranches.Add(new PriceTranche(additionalCost / additionalAvailable, additionalAvailable, "insta"));
                    return TakeCheapestTranches(tranches, quantity);
                }
                return staticTranches;
            }
        }

        private static IReadOnlyList<PriceTranche> TakeAdditionalTranches(IEnumerable<PriceTranche> tranches, long quantity,
            IReadOnlyList<PriceTranche> alreadyLoaded)
        {
            var remaining = tranches.Select(t => new PriceTranche(t.UnitPrice, t.Capacity, t.Source)).ToList();
            foreach (var loaded in alreadyLoaded)
            {
                var left = loaded.Capacity;
                for (var i = 0; i < remaining.Count && left > 0; i++)
                {
                    var tranche = remaining[i];
                    if (tranche.Source != loaded.Source || tranche.UnitPrice != loaded.UnitPrice || tranche.Capacity <= 0)
                        continue;
                    var skipped = Math.Min(left, tranche.Capacity);
                    remaining[i] = new PriceTranche(tranche.UnitPrice, tranche.Capacity - skipped, tranche.Source);
                    left -= skipped;
                }
            }
            return TakeCheapestTranches(remaining, quantity);
        }

        private static IReadOnlyList<PriceTranche> TakeCheapestTranches(IEnumerable<PriceTranche> tranches, long quantity)
        {
            var result = new List<PriceTranche>();
            var remaining = quantity;
            foreach (var tranche in tranches.Where(t => t.Capacity > 0 && t.UnitPrice >= 0).OrderBy(t => t.UnitPrice))
            {
                if (remaining <= 0)
                    break;
                var taken = Math.Min(remaining, tranche.Capacity);
                result.Add(new PriceTranche(tranche.UnitPrice, taken, tranche.Source));
                remaining -= taken;
            }
            return result;
        }

        /// <summary>Returns the shared bazaar batch for this pass, fetching it once on first use.</summary>
        private Task<BazaarBatch> GetBazaarBatchAsync(HashSet<string> bazaarItems)
        {
            if (bazaarBatchTask != null)
                return bazaarBatchTask;
            lock (bazaarBatchLock)
                bazaarBatchTask ??= FetchBazaarBatchAsync(bazaarItems);
            return bazaarBatchTask;
        }

        private async Task<BazaarBatch> FetchBazaarBatchAsync(HashSet<string> bazaarItems)
        {
            var pricesTask = GetAllBazaarPricesAsync();
            var booksTask = GetAllOrderBooksAsync(bazaarItems);
            await Task.WhenAll(pricesTask, booksTask);
            var prices = await pricesTask;
            // the pass prices buy orders from the top order averaged over the last minutes (see TopBuyOrderAverage),
            // frozen here like the rest of the batch so every item of the pass sees the same value
            var now = DateTime.UtcNow;
            topBuyOrderAverage.Record(prices.Values, now);
            var averages = prices.ToDictionary(p => p.Key, p => topBuyOrderAverage.Average(p.Key, p.Value.SellPrice, now));
            return new BazaarBatch(await booksTask, prices, averages);
        }

        private async Task<Dictionary<string, Bazaar.Client.Model.ItemPrice>> GetAllBazaarPricesAsync()
        {
            var map = new Dictionary<string, Bazaar.Client.Model.ItemPrice>();
            try
            {
                var prices = await bazaarApi.GetAllPricesAsync();
                if (prices != null)
                    foreach (var price in prices)
                        if (price?.ProductId != null)
                            map[price.ProductId] = price;
            }
            catch (Exception)
            {
                // Degrade gracefully: without summary prices only npc + order book tranches are used.
            }
            return map;
        }

        private async Task<Dictionary<string, Bazaar.Client.Model.OrderBook>> GetAllOrderBooksAsync(HashSet<string> bazaarItems)
        {
            try
            {
                var books = await orderBookApi.GetOrderBooksAsync(bazaarItems.ToList());
                if (books != null)
                    return new Dictionary<string, Bazaar.Client.Model.OrderBook>(books);
            }
            catch (Exception)
            {
                // Degrade gracefully: without order books, large orders fall back to the summary buy price.
            }
            return new Dictionary<string, Bazaar.Client.Model.OrderBook>();
        }

        private Task<PriceResponse> GetAhPriceAsync(string tag, long quantity)
        {
            return ahPriceCache.GetOrAdd((tag, quantity), async request =>
            {
                try
                {
                    return await GetPriceFor(request.tag, request.quantity);
                }
                catch (HttpRequestException)
                {
                    return null;
                }
            });
        }

        /// <summary>
        /// Minimum age in seconds an auction house BIN must have to count towards ingredient cost.
        /// Freshly listed underpriced BINs are sniped within seconds, so including them makes
        /// flips look profitable that are not achievable.
        /// </summary>
        internal const int MinIngredientAuctionAgeSeconds = 120;

        internal static string BuildCurrentPriceUrl(string baseUrl, string itemTag, long count)
        {
            return $"{baseUrl}/api/item/price/{System.Web.HttpUtility.UrlEncode(itemTag)}/current?count={count}&minAgeSeconds={MinIngredientAuctionAgeSeconds}";
        }

        protected virtual async Task<PriceResponse> GetPriceFor(string itemTag, long count)
        {
            var baseUrl = config["API_BASE_URL"];
            if (baseUrl == "https://sky.coflnet.com")
                await Task.Delay(600); // avoid rate limiting
            var url = BuildCurrentPriceUrl(config["API_BASE_URL"], itemTag, count);
            var response = await client.GetStringAsync(url);
            if (string.IsNullOrEmpty(response))
            {
                Console.WriteLine($"FATAL: Requesting {url} failed with empty response");
                await Task.Delay(1000);
                response = await client.GetStringAsync(url);
            }
            try
            {
                return JsonSerializer.Deserialize<PriceResponse>(response);
            }
            catch (System.Text.Json.JsonException)
            {
                Console.WriteLine($"FATAL: Requesting {url} failed with invalid response '{response}'");
                return new PriceResponse()
                {
                    Available = 0,
                    BuyPrice = 10_000_000_000,
                    SellPrice = 0
                };
            }
        }

        public IEnumerable<Ingredient> NeedCount(ItemData item)
        {
            return AggregateSlots(item.GetIngredients());
        }
        private IEnumerable<Ingredient> GetIngredientsFromSlots(ItemData item)
        {
            return ParseSlots(item.GetIngredients());
        }

        /// <summary>Aggregates one recipe's raw NEU slot strings (e.g. "GOLD_INGOT:5") into tag+count
        /// ingredients (same variant/name parsing as <see cref="ParseSlots"/>, then grouped by tag).</summary>
        private List<Ingredient> AggregateSlots(IEnumerable<string> slots)
        {
            return ParseSlots(slots).GroupBy(i => i.ItemId).Select(i => new Ingredient()
            {
                ItemId = i.Key,
                Count = i.Sum(single => single.Count),
                Type = i.First().Type
            }).ToList();
        }

        /// <summary>Parses raw NEU slot strings ("TAG" or "TAG:count") into individual ingredients,
        /// converting NEU-style names via <see cref="ConvertNeuToTag"/>.</summary>
        private IEnumerable<Ingredient> ParseSlots(IEnumerable<string> slots)
        {
            foreach (var ingredient in slots ?? Enumerable.Empty<string>())
            {
                if (string.IsNullOrEmpty(ingredient))
                    continue;
                var parts = ingredient.Split(':');
                yield return new Ingredient()
                {
                    ItemId = ConvertNeuToTag(parts.First()),
                    Count = parts.Length == 1 ? 1 : (int)float.Parse(parts[1])
                };
            }
        }

        public string ConvertNeuToTag(string neu)
        {
            if (neu.Contains(";"))
                return neu.Replace('-', ':');
            return neu;
        }

        private static readonly System.Text.RegularExpressions.Regex VariantTagPattern =
            new(@"^([A-Za-z0-9_]+)-(\d+)$", System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>
        /// Converts a NEU-style legacy Minecraft "id-damage" variant tag (e.g. "INK_SACK-4", "LOG-1",
        /// "STAINED_GLASS-14", "CARPET-14") into the legacy "id:damage" colon form the real npc-cost and
        /// bazaar market data key these items by. Tags that don't match the trailing-numeric-variant
        /// pattern (the vast majority - normal items never look like this) are returned unchanged, so
        /// this can be applied unconditionally at the market lookup boundary without regressing them.
        /// </summary>
        internal static string ToVariantMarketTag(string tag)
        {
            if (string.IsNullOrEmpty(tag))
                return tag;
            var match = VariantTagPattern.Match(tag);
            return match.Success ? $"{match.Groups[1].Value}:{match.Groups[2].Value}" : tag;
        }

        /// <summary>Market adapter exposing npc + bazaar/auction pricing to the realistic calculator.</summary>
        private class MarketSource : IMarketSource
        {
            private readonly CalculatorService service;
            private readonly HashSet<string> bazaarItems;
            public MarketSource(CalculatorService service, HashSet<string> bazaarItems)
            {
                this.service = service;
                this.bazaarItems = bazaarItems;
            }
            public Task<IReadOnlyList<PriceTranche>> GetBuyTranchesAsync(string tag, long quantity, IReadOnlyList<PriceTranche> alreadyLoaded)
                => service.GetBuyTranchesAsync(tag, bazaarItems, quantity, alreadyLoaded);
        }

        /// <summary>Recipe adapter exposing the craftable item lookup to the realistic calculator.</summary>
        internal class RecipeSource : IRecipeSource
        {
            private readonly CalculatorService service;
            private readonly Dictionary<string, ItemData> lookup;
            private readonly string rootTag;
            /// <param name="rootTag">the item being priced, the only one allowed to use an unverified discovered recipe</param>
            public RecipeSource(CalculatorService service, Dictionary<string, ItemData> lookup, string rootTag)
            {
                this.service = service;
                this.lookup = lookup;
                this.rootTag = rootTag;
            }
            public bool TryGetRecipes(string tag, out IReadOnlyList<RecipeOption> recipes)
            {
                recipes = null;
                if (!lookup.TryGetValue(tag, out var data) && !ManualConversions.TryGetValue(tag, out data))
                    return false;
                if (data.Source == DiscoveredRecipeService.SourceName && tag != rootTag)
                    return false; // uploaded by players: could be forged, must not lower the cost of other crafts
                var list = service.EnumerateRecipeCandidates(data)
                    .Where(c => IsRecursiveCraftCandidate(c.recipeType, c.ingredients))
                    .Select(c => new RecipeOption(c.ingredients.Select(i => (i.ItemId, i.Count)).ToList(), c.yield,
                        c.recipeType == "forge" ? data.recipes[0].duration : 0,
                        c.recipeType == "forge" ? ForgeRequirementLookup.GetHotmTier(data) ?? 0 : null))
                    .ToList();
                if (list.Count == 0)
                    return false;
                recipes = list;
                return true;
            }
        }
    }
}
