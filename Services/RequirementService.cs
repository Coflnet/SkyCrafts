using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Coflnet.Sky.Core.Services;
using Coflnet.Sky.Crafts.Models;
using Coflnet.Sky.PlayerState.Client.Api;
using Microsoft.Extensions.Logging;

namespace Coflnet.Sky.Crafts.Services;

public partial class RequirementService
{
    private CollectionService collectionService;
    private IItemsApi itemsApi;
    private ILogger<RequirementService> logger;
    private ConcurrentDictionary<string, (RequiredSkill, RequiredCollection collection, RequiredCollection slayer, DateTime expires)> skillCache = new();
    private HypixelItemService hypixelItemService;
    public RequirementService(CollectionService collectionService, IItemsApi itemsApi, ILogger<RequirementService> logger, HypixelItemService hypixelItemService)
    {
        this.collectionService = collectionService;
        this.itemsApi = itemsApi;
        this.logger = logger;
        this.hypixelItemService = hypixelItemService;
    }

    [GeneratedRegex(@"§[\da-f]")]
    private static partial Regex MinecraftFormatRemoveRegex();
    public async Task AssignRequirements(ItemData item, ProfitableCraft result, System.Collections.Generic.IReadOnlyDictionary<string, ProfitableCraft> crafts)
    {
        if (result.ReqCollection == default || result.Ingredients.Any(i => i?.Type == "craft"))
        {
            var name = MinecraftFormatRemoveRegex().Replace(item.displayname, "");
            result.ReqCollection = await collectionService.GetRequiredCollection(name);
            foreach (var ingridient in result.Ingredients.Where(i => i?.Type == "craft"))
            {
                if (crafts.TryGetValue(ingridient.ItemId, out var subItem) && subItem.ReqCollection != default && result.ReqCollection == default)
                {
                    result.ReqCollection = subItem.ReqCollection;
                }
            }
        }
        if (item.Requirements?.Count > 0)
            ApplyRequirementLines(result, item.Requirements);
        var items = await hypixelItemService.GetItemsAsync();
        if (!string.IsNullOrEmpty(item.slayer_req))
        {
            var level = int.Parse(item.slayer_req.Split("_").Last());
            if (!string.IsNullOrEmpty(item.crafttext))
            {
                var craftText = Regex.Match(item.crafttext, @"Slayer (\d*)");
                if (craftText.Success)
                    level = int.Parse(craftText.Groups[1].Value);
            }
            result.ReqSlayer = new Models.RequiredCollection()
            {
                Name = item.slayer_req.Split("_").First(),
                Level = level
            };
        }
        else
        {
            if (items.TryGetValue(item.internalname, out var hypixelData) && (hypixelData.Requirements?.Any(r => r.Type == "SLAYER") ?? false))
            {
                var slayerReq = hypixelData.Requirements.FirstOrDefault(r => r.Type == "SLAYER");
                if (slayerReq != null)
                {
                    result.ReqSlayer = new RequiredCollection()
                    {
                        Name = slayerReq.SlayerBossType,
                        Level = slayerReq.Level
                    };
                    return;
                }
            }
            var SlayerLine = item.lore?.Where(l => l.Contains("Slayer ")).FirstOrDefault();
            if (SlayerLine != null)
            {
                var match = Regex.Match(MinecraftFormatRemoveRegex().Replace(SlayerLine, ""), @"☠ Requires (.*) Slayer (\d)");
                if (match.Success)
                {
                    result.ReqSlayer = new RequiredCollection()
                    {
                        Name = match.Groups[1].Value,
                        Level = int.Parse(match.Groups[2].Value)
                    };
                }

            }
        }

        if (result.ReqSkill == default)
        {
            try
            {
                if (skillCache.TryGetValue(result.ItemId, out var cache) && cache.expires.AddHours(1) > DateTime.UtcNow)
                {
                    result.ReqSkill = cache.Item1;
                    if (cache.collection != default)
                        result.ReqCollection = cache.collection;
                    if (cache.slayer != default)
                        result.ReqSlayer = cache.slayer;
                }
                else
                {
                    await AssignSkillRequirement(item, result);
                    skillCache[result.ItemId] = (result.ReqSkill, result.ReqCollection, result.ReqSlayer, DateTime.UtcNow);
                }
            }
            catch (System.Exception e)
            {
                logger.LogError(e, $"Error while assigning skill requirement for {item.internalname}");
            }
        }
    }

    private async Task AssignSkillRequirement(ItemData item, ProfitableCraft result)
    {
        var recipes = await itemsApi.ApiItemsRecipeTagGetAsync(result.ItemId);
        if (recipes.Count == 0)
            return;
        var recipe = recipes.OrderByDescending(r => r.Requirements.Count).ThenByDescending(r => r.LastUpdated).First();
        ApplyRequirementLines(result, recipe.Requirements);
        logger.LogInformation("Applied requirements for {Tag}", result.ItemId);
    }

    /// <summary>
    /// Reads skill, slayer and collection requirement lines as captured from the in-game recipe view
    /// (e.g. "§7Requires §aCopper Collection V§c") into the craft. Lines that do not match are ignored.
    /// </summary>
    internal static void ApplyRequirementLines(ProfitableCraft result, IEnumerable<string> requirements)
    {
        var lines = requirements?.ToList() ?? [];
        var skill = Regex.Match(lines.FirstOrDefault(r => r.Contains("Skill ")) ?? "", @"§a(.*) Skill (\d+)");
        if (skill.Success)
            result.ReqSkill = new RequiredSkill() { Name = skill.Groups[1].Value, Level = int.Parse(skill.Groups[2].Value) };
        var slayer = Regex.Match(lines.FirstOrDefault(r => r.Contains("Slayer ")) ?? "", @"§cRequires §.(.*) Slayer (\d+)");
        if (slayer.Success)
            result.ReqSlayer = new RequiredCollection() { Name = slayer.Groups[1].Value, Level = int.Parse(slayer.Groups[2].Value) };
        var collection = Regex.Match(lines.FirstOrDefault(r => r.Contains("Collection ")) ?? "", @"Requires §.(.*) Collection (.+)§c");
        if (collection.Success)
            result.ReqCollection = new RequiredCollection()
            {
                Name = collection.Groups[1].Value,
                Level = int.TryParse(collection.Groups[2].Value, out var level) ? level : Roman.From(collection.Groups[2].Value)
            };
    }
}
