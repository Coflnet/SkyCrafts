using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Crafts.Models;
using Coflnet.Sky.PlayerState.Client.Api;
using Microsoft.Extensions.Logging;
using DiscoveredRecipe = Coflnet.Sky.PlayerState.Client.Model.Recipe;

namespace Coflnet.Sky.Crafts.Services;

/// <summary>
/// Crafting recipes players opened in-game, collected by SkyUserState. They fill the gap for items
/// that are not in the NEU repo yet (it is only cloned at image build time). NEU stays authoritative.
/// The data is uploaded by mod users and therefore untrusted: items must exist in the Hypixel item list,
/// and discovered items are only used as top-level crafts, never as sub-recipes of other crafts.
/// </summary>
public class DiscoveredRecipeService(IItemsApi itemsApi, ILogger<DiscoveredRecipeService> logger,
    Func<Task<IReadOnlyDictionary<string, string>>> loadItemNames)
{
    public const string SourceName = "discovered";
    private const int GridSlots = 9;

    private IReadOnlyList<ItemData> current = [];

    /// <summary>The last successfully loaded discovered recipes, replaced by reference on every refresh.</summary>
    public IReadOnlyList<ItemData> Current => current;

    /// <summary>Loads the recipes again; on any error the previous data is kept.</summary>
    public async Task<bool> RefreshAsync(NeuCatalog neu, CancellationToken token = default)
    {
        try
        {
            var names = await loadItemNames();
            var recipes = await itemsApi.ApiItemsRecipeGetAsync(0, token);
            current = Convert(recipes, names, neu);
            logger.LogInformation("Loaded {Count} discovered recipes", current.Count);
            return true;
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not load discovered recipes, keeping {Count} previous ones", current.Count);
            return false;
        }
    }

    /// <summary>
    /// Newest valid recipe per result tag (a newer unusable capture does not hide an older good one), only for
    /// items NEU does not know.
    /// </summary>
    public static List<ItemData> Convert(IEnumerable<DiscoveredRecipe> recipes, IReadOnlyDictionary<string, string> itemNames, NeuCatalog neu)
    {
        var known = new KnownItems(itemNames, neu);
        return (recipes ?? [])
            .Where(r => !string.IsNullOrEmpty(r?.Tag))
            .GroupBy(r => NormalizeTag(r.Tag))
            .Select(g => g.OrderByDescending(r => r.LastUpdated).Select(r => ToItem(r, known)).FirstOrDefault(i => i != null))
            .Where(i => i != null)
            .ToList();
    }

    /// <summary>SkyUserState uses "ID:damage", NEU "ID-damage".</summary>
    internal static string NormalizeTag(string tag) => tag?.Replace(':', '-');

    private static ItemData ToItem(DiscoveredRecipe recipe, KnownItems known)
    {
        var resultTag = NormalizeTag(recipe.Tag);
        if (known.Neu.Knows(resultTag) || !known.Contains(resultTag))
            return null;
        var slots = ReadSlots(recipe, resultTag, known);
        if (slots == null)
            return null;
        var newRecipe = new NewRecipe()
        {
            type = "crafting",
            inputs = slots.Where(s => s != null).ToList(),
            result = resultTag,
            count = Math.Max(1, recipe.ResultCount)
        };
        ApplyGrid(newRecipe, slots);
        if (known.Neu.IsOtherItemsGrid(resultTag, newRecipe))
            return null;
        return new ItemData()
        {
            itemid = resultTag,
            internalname = resultTag,
            displayname = known.NameOf(resultTag),
            Type = "crafting",
            Source = SourceName,
            Requirements = recipe.Requirements?.ToList(),
            recipes = [newRecipe]
        };
    }

    /// <summary>"TAG:count" per grid slot (null for empty slots) or null when the recipe is unusable.</summary>
    private static string[] ReadSlots(DiscoveredRecipe recipe, string resultTag, KnownItems known)
    {
        var ingredients = recipe.Ingredients;
        if (ingredients == null || ingredients.Count == 0 || ingredients.Count > GridSlots)
            return null;
        var slots = new string[ingredients.Count];
        for (int i = 0; i < slots.Length; i++)
        {
            var (tag, amount) = (NormalizeTag(ingredients[i]?.Key), ingredients[i]?.Value ?? 0);
            if (string.IsNullOrEmpty(tag) && amount == 0)
                continue; // empty crafting slot
            if (!IsValidIngredient(resultTag, tag, amount, known))
                return null;
            slots[i] = $"{tag}:{amount}";
        }
        return slots.Any(s => s != null) ? slots : null;
    }

    private static bool IsValidIngredient(string resultTag, string tag, int amount, KnownItems known)
    {
        return !string.IsNullOrWhiteSpace(tag) && amount > 0 && tag != resultTag && known.Contains(tag);
    }

    private static void ApplyGrid(Recipe grid, string[] slots)
    {
        string Slot(int i) => i < slots.Length ? slots[i] : null;
        grid.A1 = Slot(0);
        grid.A2 = Slot(1);
        grid.A3 = Slot(2);
        grid.B1 = Slot(3);
        grid.B2 = Slot(4);
        grid.B3 = Slot(5);
        grid.C1 = Slot(6);
        grid.C2 = Slot(7);
        grid.C3 = Slot(8);
    }

    /// <summary>NEU items followed by the discovered ones for tags NEU has no recipe for.</summary>
    public static List<ItemData> Merge(IEnumerable<ItemData> neu, IEnumerable<ItemData> discovered)
    {
        var merged = neu.ToList();
        var known = merged.Select(i => i.internalname).ToHashSet();
        merged.AddRange(discovered.Where(d => !known.Contains(d.internalname)));
        return merged;
    }

    /// <summary>Tags that exist in the Hypixel item list or NEU; legacy variants ("LOG-2") count via their base id.</summary>
    private class KnownItems(IReadOnlyDictionary<string, string> names, NeuCatalog neu)
    {
        public NeuCatalog Neu => neu;

        public bool Contains(string tag)
        {
            if (names.ContainsKey(tag) || neu.Knows(tag))
                return true;
            var dash = tag.LastIndexOf('-');
            return dash > 0 && int.TryParse(tag[(dash + 1)..], out _) && Contains(tag[..dash]);
        }

        public string NameOf(string tag)
        {
            return names.TryGetValue(tag, out var name) && !string.IsNullOrEmpty(name) ? name : tag;
        }
    }
}
