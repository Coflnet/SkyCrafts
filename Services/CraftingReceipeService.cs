using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Coflnet.Sky.Crafts.Models;
using System;
using System.Linq;
using Coflnet.Sky.Core.Services;

namespace Coflnet.Sky.Crafts.Services;

public class CraftingRecipeService(HypixelItemService itemService, PlayerState.Client.Api.IItemsApi itemsApi)
{
    /// <summary>Every item id the NEU repo has a file for, with or without a recipe.</summary>
    public ISet<string> NeuItemTags()
    {
        return Directory.EnumerateFiles("itemData/items", "*.json")
            .Select(Path.GetFileNameWithoutExtension)
            .ToHashSet();
    }

    public IEnumerable<ItemData> CraftAbleItems()
    {
        var levelBooks = new List<ItemData>();
        foreach (var itemPath in Directory.EnumerateFiles("itemData/items"))
        {
            ItemData item = null;
            try
            {
                item = JsonSerializer.Deserialize<ItemData>(File.ReadAllText(itemPath));
            }
            catch (Exception e)
            {
                Console.WriteLine("Error on: " + itemPath);
                Console.WriteLine(e);
            }
            if (EnchantBookRecipes.IsLevelBook(item))
            {
                // enchanted books are normalized and get anvil recipes once all levels are known
                levelBooks.Add(item);
                continue;
            }
            // item needs to have a dedicated recipe
            if (item?.recipe != null || item?.recipes != null && item.recipes.Count > 0 && (item.recipes[0].type == "forge" || item.recipes[0].type == "crafting"))
                yield return item;
            if (itemPath.Contains("_NPC.json"))
            {
                var npc = JsonSerializer.Deserialize<NPC>(File.ReadAllText(itemPath));
                if (npc.recipes == null)
                {
                    continue;
                }
                foreach (var recipe in npc.recipes)
                {
                    yield return PortToItem(recipe, npc.displayname);
                }
            }
        }
        foreach (var book in EnchantBookRecipes.PrepareCraftableBooks(levelBooks))
            yield return book;
        var carpentry = JsonSerializer.Deserialize<Dictionary<string, List<Ingredient>>>(File.ReadAllText("Data/carpentry.json"));
        foreach (var recipe in carpentry)
        {
            yield return new ItemData()
            {
                itemid = recipe.Key,
                internalname = recipe.Key,
                displayname = recipe.Key,
                Type = "carpentry",
                recipes =
                    [
                        new NewRecipe()
                        {
                            type = "carpentry",
                            inputs = recipe.Value.ConvertAll(i => i.ItemId.Replace(":","-") + ":" + i.Count),
                            result = recipe.Key
                        }
                    ]
            };
        }
    }

    private static ItemData PortToItem(NPCRecipe recipe, string displayname)
    {
        var parts = recipe.result.Split(':');
        if (parts.Length < 2)
        {
            Console.WriteLine($"Invalid NPC recipe result: {recipe.result} from {string.Join(",", recipe.cost)}");
            parts = new[] { parts[0], "1" }; // default to 1 if no count is specified
        }
        return new ItemData()
        {
            itemid = parts[0],
            internalname = parts[0],
            displayname = parts[0],
            crafttext = $"Bought from {displayname?.Substring(2)}",
            Type = "npc",
            recipes =
                [
                    new NewRecipe()
                    {
                        type = recipe.type,
                        inputs = recipe.cost,
                        result = recipe.result,
                        count =  float.TryParse(parts[1], out var count) ? (int)count : 1
                    }
                ]
        };
    }

    public async Task<Recipe> GetRecipe(string id)
    {
        var itemData = await GetItemData(id);
        return itemData?.recipe ?? itemData?.recipes?.FirstOrDefault();
    }

    public async Task<ItemData> GetItemData(string id)
    {
        var path = $"itemData/items/{id}.json";
        if (!File.Exists(path))
            return null;
        return JsonSerializer.Deserialize<ItemData>(await File.ReadAllTextAsync(path));
    }

    public static long CalculatePrestigeCoinCost(string itemId, IEnumerable<Ingredient> ingredients)
    {
        long sum = 1935000;
        var teeth = ingredients.FirstOrDefault(x => x.ItemId == "KUUDRA_TEETH")?.Count ?? 0;
        sum += teeth switch { 10 => 2000000, 20 => 5000000, 50 => 10000000, 80 => 20000000, _ => 0 };
        return sum;
    }

    internal async Task<IEnumerable<ItemData>> LoadExtraCraftable()
    {
        var items = await itemService.GetItemsAsync();
        return items.Where(i => i.Value.prestige != null).Select(i =>
        {
            var item = i.Value;
            var ingredients = item.UpgradeCosts.SelectMany(uc => uc).Concat(item.prestige.costs)
                .GroupBy(i => i.Type == "ESSENCE" ? $"ESSENCE_{i.EssenceType}" : i.ItemId)
                .Select(g => new Ingredient()
                {
                    ItemId = g.Key,
                    Count = g.Sum(i => i.Amount)
                }).ToList();
            var coinCost = CalculatePrestigeCoinCost(i.Key, ingredients);
            var recipe = new NewRecipe()
            {
                inputs = ingredients.Select(i => i.ItemId.Replace(":", "-") + ":" + i.Count)
                    .Append($"SKYBLOCK_COIN:{coinCost}")
                    .Append(i.Key + ":1").ToList(),
                type = "malik",
                result = item.prestige.item_id,
            };
            return new ItemData()
            {
                internalname = recipe.result,
                displayname = items[recipe.result].Name,
                Type = "malik",
                recipes = [recipe]
            };
        });
    }
}
