using System;
using System.Collections.Generic;
using System.Linq;
using Coflnet.Sky.Crafts.Models;

namespace Coflnet.Sky.Crafts.Services;

/// <summary>
/// What the NEU repo already covers, so discovered recipes only fill real gaps:
/// every item id NEU has a file for (with or without a recipe) and which item each NEU crafting grid belongs to.
/// </summary>
public sealed class NeuCatalog
{
    public static readonly NeuCatalog Empty = new([], []);

    private readonly HashSet<string> tags;
    private readonly ILookup<string, string> gridOwners;

    /// <param name="craftable">NEU items with recipes.</param>
    /// <param name="itemTags">Every NEU item id, including items NEU knows are not crafted.</param>
    public NeuCatalog(IEnumerable<ItemData> craftable, IEnumerable<string> itemTags)
    {
        var items = craftable.ToList();
        tags = items.Select(i => i.internalname).Concat(itemTags).Where(t => t != null).ToHashSet();
        gridOwners = items
            .SelectMany(i => CraftingSignatures(i).Select(signature => (signature, i.internalname)))
            .ToLookup(g => g.signature, g => g.internalname);
    }

    /// <summary>
    /// NEU lists items that are not crafted without a recipe (0.28 removed the bait and Pufferfish Mask recipes),
    /// so a known item never takes a discovered recipe; a capture from before such a removal would bring it back.
    /// </summary>
    public bool Knows(string tag) => tag != null && tags.Contains(tag);

    /// <summary>
    /// A discovered grid that NEU lists for another item is a misattributed capture: the result was read for a
    /// different item than the grid (seen live: the Bat Person Ring grid stored as Giant's Sword).
    /// </summary>
    public bool IsOtherItemsGrid(string resultTag, Recipe grid)
    {
        var signature = GridSignature(grid);
        return signature != null && gridOwners[signature].Any(owner => owner != resultTag);
    }

    private static IEnumerable<string> CraftingSignatures(ItemData item)
    {
        IEnumerable<Recipe> grids = (item.recipes ?? []).Where(r => r?.type is null or "crafting");
        return grids.Prepend(item.recipe)
            .Select(GridSignature)
            .Where(signature => signature != null)
            .Distinct();
    }

    /// <summary>
    /// The shape moved to the top-left corner with its cells ("TAG:count", a bare NEU "TAG" counts as one),
    /// so a shifted grid matches but IRON_AXE and IRON_PICKAXE (same ingredients, other shape) do not.
    /// Null for an empty grid.
    /// </summary>
    internal static string GridSignature(Recipe recipe)
    {
        var cells = Cells(recipe).ToList();
        if (cells.Count == 0)
            return null;
        var top = cells.Min(c => c.Row);
        var left = cells.Min(c => c.Column);
        return string.Join('|', cells.Select(c => $"{c.Row - top}{c.Column - left}={c.Value}"));
    }

    private static IEnumerable<(int Row, int Column, string Value)> Cells(Recipe recipe)
    {
        var slots = recipe?.GetIngredients().ToList() ?? [];
        for (var i = 0; i < slots.Count; i++)
        {
            var value = slots[i]?.Trim();
            if (string.IsNullOrEmpty(value))
                continue;
            yield return (i / 3, i % 3, value.Contains(':') ? value : value + ":1");
        }
    }
}
