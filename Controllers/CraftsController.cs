using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Crafts.Models;
using Coflnet.Sky.Crafts.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Coflnet.Sky.Crafts.Controllers
{
    [ApiController]
    [Route("[controller]")]
    public class CraftsController : ControllerBase
    {
        private readonly ILogger<CraftsController> _logger;
        private UpdaterService updaterService;
        private CraftingRecipeService craftingRecipeService;
        private CalculatorService calculatorService;

        public CraftsController(ILogger<CraftsController> logger, UpdaterService updaterService, CraftingRecipeService craftingRecipeService, CalculatorService calculatorService)
        {
            _logger = logger;
            this.updaterService = updaterService;
            this.craftingRecipeService = craftingRecipeService;
            this.calculatorService = calculatorService;
        }

        [HttpGet]
        [ResponseCache(Duration = 30, Location = ResponseCacheLocation.Any, NoStore = false)]
        public IEnumerable<ProfitableCraft> Get()
        {
            return GetProfitable();
        }

        /// <summary>
        /// Profitable craft flips
        /// </summary>
        [HttpGet]
        [Route("profit")]
        [ResponseCache(Duration = 30, Location = ResponseCacheLocation.Any, NoStore = false)]
        public IEnumerable<ProfitableCraft> GetProfitable()
        {
            return updaterService.Crafts.Values.Where(e => e is { RequirementsPending: false }).Where(c =>
                CoversTax(c) && !c.Ingredients.Where(i => i.Cost <= 0).Any() && (c.Type == null || c.Type == "crafting") && c.Volume > 2);
        }

        /// <summary>
        /// Profitable npc flips
        /// </summary>
        [HttpGet]
        [Route("profit/npc")]
        [ResponseCache(Duration = 30, Location = ResponseCacheLocation.Any, NoStore = false)]
        public IEnumerable<ProfitableCraft> GetProfitableNpc()
        {
            return updaterService.Crafts.Values.Where(e => e is { RequirementsPending: false }).Where(c =>
                CoversTax(c) && !c.Ingredients.Where(i => i.Cost <= 0).Any() && (c.Type == "npc" || c.Type == "npc_shop")&& c.Volume > 2);
        }

        private bool CoversTax(ProfitableCraft c) => c.CraftCost < (updaterService.BazaarItems.Contains(c.ItemId)
            ? c.SellPrice * 0.9875 // https://hypixelskyblock.minecraft.wiki/w/Bazaar
            : c.SellPrice * (1 - GetFeeRateForStartingBid((long)c.SellPrice) / 100) - 1);

        static DateTime DerpyStart = new DateTime(2024, 8, 26, 7, 15, 0);
        /// <summary>
        /// Percent lost to listing and claiming, copy of FlipInstance in SkyBackendForFrontend
        /// </summary>
        public static float GetFeeRateForStartingBid(long targetPrice, DateTime? date = null)
        {
            date ??= DateTime.UtcNow;
            var hoursSince = (date.Value - DerpyStart).TotalHours;
            var isDerpy = (hoursSince % (124 * 24)) < 124 && hoursSince > 0;
            var reduction = targetPrice < 10_000_000 ? 1 : targetPrice < 100_000_000 ? 2 : 2.5f;
            // claiming costs 1% above 1M (derpy 4xes it) and always leaves the seller at least 1M
            if (targetPrice > 1_000_000)
                reduction += Math.Min(isDerpy ? 4 : 1, 100 - 100_000_000f / targetPrice);
            return reduction;
        }

        /// <summary>
        /// Returns craft prices of all know craftable items
        /// </summary>
        [HttpGet]
        [Route("all")]
        [ResponseCache(Duration = 60, Location = ResponseCacheLocation.Any, NoStore = false)]
        public IEnumerable<ProfitableCraft> GetAll()
        {
            return updaterService.Crafts.Values.Where(c => c != null).OrderByDescending(c => c.SellPrice - c.CraftCost);
        }

        public record PublishedUnitCost(double? Cost, DateTime LastUpdated, double? CarpentryLimit = null);

        [HttpGet("unit-costs")]
        public ActionResult<Dictionary<string, PublishedUnitCost>> GetUnitCosts()
        {
            if (!updaterService.IteratedAll)
                return StatusCode(503);
            var costs = new Dictionary<string, PublishedUnitCost>();
            foreach (var (tag, craft) in updaterService.Crafts)
            {
                if (craft is not { CraftCost: > 0 } || !double.IsFinite(craft.CraftCost))
                    continue;
                // Sniper's carpentry ceiling also applies to furniture with unobtainable ingredients.
                double? carpentryLimit = craft.Type == "carpentry" ? Math.Min(craft.CraftCost, 10_000) : null;
                if (!craft.Unobtainable || carpentryLimit.HasValue)
                    costs[tag] = new(craft.Unobtainable ? null : craft.CraftCost, craft.LastUpdated, carpentryLimit);
            }
            return costs;
        }

        [HttpGet]
        [Route("acquisition/{itemTag}")]
        [ResponseCache(Duration = 5, Location = ResponseCacheLocation.Any, VaryByQueryKeys = new[] { "quantity", "forceCraft" })]
        public async Task<ActionResult<CraftAcquisitionPlan>> GetAcquisition(string itemTag, long quantity = 1, bool forceCraft = false)
        {
            if (quantity < 1)
                return BadRequest("quantity must be positive");
            var plan = await calculatorService.GetAcquisitionPlanAsync(itemTag, quantity, updaterService.Recipes, updaterService.BazaarItems, forceCraft);
            return plan == null ? NotFound() : plan;
        }
        /// <summary>
        /// Get the recipe for a specific item
        /// </summary>
        [HttpGet]
        [Route("recipe/{itemTag}")]
        [ResponseCache(Duration = 3600, Location = ResponseCacheLocation.Any, NoStore = false)]
        public async Task<Recipe> GetRecipe(string itemTag)
        {
            // synthetic items (e.g. ENCHANTMENT_LUCK_5 anvil recipes) have no NEU file, use the loaded lookup
            var loaded = updaterService.GetRecipe(itemTag);
            return await craftingRecipeService.GetRecipe(itemTag)
                ?? loaded?.recipe ?? loaded?.recipes?.FirstOrDefault();
        }
        /// <summary>
        /// Returns true if all items been calculated once.
        /// Necessary for determining if batch requests return valid responses
        /// </summary>
        [HttpGet]
        [Route("ready")]
        [ResponseCache(Duration = 5, Location = ResponseCacheLocation.Any, NoStore = false)]
        public ActionResult GetReady()
        {
            if (updaterService.IteratedAll)
                return Ok();
            else
                return this.Problem("Not ready yet", statusCode: 503);
        }

        [HttpGet]
        [Route("neu/{itemTag}")]
        public async Task<ItemData> GetNeu(string itemTag)
        {
            return await craftingRecipeService.GetItemData(itemTag)
             ?? updaterService.GetRecipe(itemTag);
        }
    }
}
