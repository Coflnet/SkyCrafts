using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;

namespace Coflnet.Sky.Crafts.Models;
public class ItemData
{
    public string itemid { get; set; }
    public string displayname { get; set; }
    public List<string> lore { get; set; }
    public Recipe recipe { get; set; }
    public List<NewRecipe> recipes { get; set; }
    public string internalname { get; set; }
    public string slayer_req { get; set; }
    public string crafttext { get; set; }
    public string Type { get; set; }
    /// <summary>Where the recipe came from, null for the NEU repo, <see cref="Services.DiscoveredRecipeService.SourceName"/> for recipes players opened in-game.</summary>
    public string Source { get; set; }
    /// <summary>Raw requirement lines of a discovered recipe (e.g. "§7Requires §aCopper Collection V§c").</summary>
    public List<string> Requirements { get; set; }

    public IEnumerable<string> GetIngredients()
    {
        if (recipe != null)
            return recipe.GetIngredients();
        else if (recipes != null && recipes.Count > 0 && (recipes[0].type == "forge" || recipes[0].type == "npc_shop" || recipes[0].type == "carpentry" ||recipes[0].type == "malik" || recipes[0].type == "anvil"))
            return recipes[0].inputs;
        if (recipes?.Count > 0 && recipes.All(r => r.type == "crafting"))
        {
            return BestRecipe().GetIngredients();
        }
        return new List<string>();
    }

    public NewRecipe BestRecipe()
    {
        return recipes?.OrderBy(r => r.GetIngredients().Count(i => i?.Contains(":") ?? false) - r.count).FirstOrDefault();
    }
}

public class NewRecipe : Recipe
{
    public string type { get; set; }
    public List<string> inputs { get; set; }
    public string overrideOutputId { get; set; }
    public int duration { get; set; }
    public string result { get; set; }
}

public class NPC
{
    public List<NPCRecipe> recipes { get; set; }
    public string displayname { get; set; }
}

public class NPCRecipe : IGetIngredients
{
    public string type { get; set; }
    public string result { get; set; }
    public List<string> cost { get; set; }

    public IEnumerable<string> GetIngredients()
    {
        return cost;
    }
}