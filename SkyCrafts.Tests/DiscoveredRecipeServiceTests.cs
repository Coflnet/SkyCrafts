using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Crafts.Models;
using Coflnet.Sky.Crafts.Services;
using Coflnet.Sky.PlayerState.Client.Api;
using Coflnet.Sky.PlayerState.Client.Model;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using Recipe = Coflnet.Sky.PlayerState.Client.Model.Recipe;

namespace SkyCrafts.Tests;

public class DiscoveredRecipeServiceTests
{
    private static readonly DateTime Now = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);

    private static Recipe Discovered(string tag, DateTime? updated = null, int resultCount = 1, params (string tag, int count)[] slots)
    {
        return new Recipe(tag,
            slots.Select(s => new StringInt32KeyValuePair(s.tag, s.count)).ToList(),
            resultCount: resultCount, requirements: [], lastUpdated: updated ?? Now);
    }

    private static readonly IReadOnlyDictionary<string, string> Names = new Dictionary<string, string>
    {
        ["COPPER_ENGINE"] = "§aCopper Engine", ["IRON_ENGINE"] = "Iron Engine", ["COPPER"] = "Copper", ["IRON_INGOT"] = "Iron",
        ["OLD"] = "o", ["NEW"] = "n", ["A"] = "a", ["X_ITEM"] = "x", ["WOOD"] = "Wood", ["WOOD_AXE"] = "Axe",
        ["REVENANT_FLESH"] = "Revenant Flesh", ["ROTTEN_FLESH"] = "Rotten Flesh", ["SELF_REFERENCE"] = "s", ["TOO_MANY"] = "t",
        ["EMPTY_ONLY"] = "e", ["NO_INGREDIENTS"] = "e", ["NULL_TAG_WITH_COUNT"] = "e", ["EMPTY_TAG"] = "e", ["ZERO_COUNT"] = "e",
        ["NEGATIVE"] = "e", ["NULL_LIST"] = "e",
    };

    private static List<ItemData> Convert(params Recipe[] recipes)
        => DiscoveredRecipeService.Convert(recipes, Names, NeuCatalog.Empty);

    private static DiscoveredRecipeService NewService(IItemsApi api)
        => new(api, NullLogger<DiscoveredRecipeService>.Instance, () => Task.FromResult(Names));


    private static Recipe Engine(DateTime? updated = null, int resultCount = 1)
        => Discovered("COPPER_ENGINE", updated, resultCount, ("COPPER", 64), (null, 0), ("IRON_INGOT", 2));

    [Fact]
    public void Convert_BuildsCraftingRecipeWithGridAndInputs()
    {
        var item = Assert.Single(Convert(Engine(resultCount: 3)));

        Assert.Equal("COPPER_ENGINE", item.internalname);
        Assert.Equal(DiscoveredRecipeService.SourceName, item.Source);
        var recipe = Assert.Single(item.recipes);
        Assert.Equal("crafting", recipe.type);
        Assert.Equal(3, recipe.count);
        Assert.Equal(["COPPER:64", "IRON_INGOT:2"], recipe.inputs);
        Assert.Equal("COPPER:64", recipe.A1);
        Assert.Null(recipe.A2);
        Assert.Equal("IRON_INGOT:2", recipe.A3);
        Assert.Equal(["COPPER:64", "IRON_INGOT:2"], item.GetIngredients().Where(s => s != null));
    }

    [Fact]
    public void Convert_NewestRecipePerTagWins()
    {
        var older = Discovered("X_ITEM", Now.AddDays(-2), 1, ("OLD", 1));
        var newer = Discovered("X_ITEM", Now, 1, ("NEW", 5));

        var item = Assert.Single(Convert(newer, older));

        Assert.Equal(["NEW:5"], item.recipes[0].inputs);
    }

    [Fact]
    public void Convert_NewerInvalidRecipeDoesNotHideOlderValidOne()
    {
        var valid = Discovered("X_ITEM", Now.AddDays(-2), 1, ("OLD", 1));
        var broken = Discovered("X_ITEM", Now, 1, ("OLD", 0));

        var item = Assert.Single(Convert(valid, broken));

        Assert.Equal(["OLD:1"], item.recipes[0].inputs);
    }

    [Fact]
    public void Convert_SkipsInvalidEntries()
    {
        var invalid = new[]
        {
            Discovered("EMPTY_ONLY", null, 1, (null, 0), (null, 0)),
            Discovered("NO_INGREDIENTS"),
            Discovered("NULL_TAG_WITH_COUNT", null, 1, (null, 3)),
            Discovered("EMPTY_TAG", null, 1, ("", 2)),
            Discovered("ZERO_COUNT", null, 1, ("A", 0)),
            Discovered("NEGATIVE", null, 1, ("A", -1)),
            Discovered("SELF_REFERENCE", null, 1, ("SELF_REFERENCE", 1), ("A", 1)),
            Discovered("UNKNOWN_INGREDIENT", null, 1, ("NOT_AN_ITEM", 1)),
            Discovered("NOT_IN_ITEM_LIST", null, 1, ("A", 1)),
            Discovered("TOO_MANY", null, 1, Enumerable.Range(0, 10).Select(i => ("A", 1)).ToArray()),
            Discovered("", null, 1, ("A", 1)),
        };
        var noIngredients = new Recipe(tag: "NULL_LIST", ingredients: null, resultCount: 1, requirements: [], lastUpdated: Now);

        Assert.Empty(Convert(invalid.Append(noIngredients).ToArray()));
    }

    [Fact]
    public void Merge_NeuRecipeWinsAndMissingTagsAreAdded()
    {
        var neu = new ItemData { internalname = "COPPER_ENGINE", Type = "crafting" };
        var discovered = Convert(Engine(), Discovered("IRON_ENGINE", null, 1, ("IRON_INGOT", 9)));

        var merged = DiscoveredRecipeService.Merge([neu], discovered);

        Assert.Equal(2, merged.Count);
        Assert.Same(neu, merged.Single(i => i.internalname == "COPPER_ENGINE"));
        Assert.Equal(DiscoveredRecipeService.SourceName, merged.Single(i => i.internalname == "IRON_ENGINE").Source);
    }

    private static ItemData BatPersonRing() => new()
    {
        internalname = "BAT_PERSON_RING", Type = "crafting", recipe = new Coflnet.Sky.Crafts.Models.Recipe
        {
            A1 = "SPOOKY_SHARD:1", A2 = "ECTOPLASM:8", A3 = "SPOOKY_SHARD:1",
            B1 = "ECTOPLASM:8", B2 = "BAT_PERSON_TALISMAN:1", B3 = "ECTOPLASM:8",
            C1 = "SPOOKY_SHARD:1", C2 = "ECTOPLASM:8", C3 = "SPOOKY_SHARD:1"
        }
    };

    private static readonly Dictionary<string, string> RingNames = new()
    {
        ["NEW_SWORD"] = "New Sword", ["SPOOKY_SHARD"] = "s", ["ECTOPLASM"] = "e", ["BAT_PERSON_TALISMAN"] = "t", ["IRON_INGOT"] = "i"
    };

    private static Recipe RingGridAs(string result, DateTime updated) => Discovered(result, updated, 1,
        ("SPOOKY_SHARD", 1), ("ECTOPLASM", 8), ("SPOOKY_SHARD", 1), ("ECTOPLASM", 8),
        ("BAT_PERSON_TALISMAN", 1), ("ECTOPLASM", 8), ("SPOOKY_SHARD", 1), ("ECTOPLASM", 8), ("SPOOKY_SHARD", 1));

    [Fact]
    public void Convert_GridNeuListsForAnotherItemFallsBackToTheOlderCapture()
    {
        // live 2026-12-08: a capture stored the Bat Person Ring grid with GIANTS_SWORD as result (48M fake profit)
        var neu = new NeuCatalog([BatPersonRing()], []);
        var good = Discovered("NEW_SWORD", Now.AddDays(-1), 1, ("IRON_INGOT", 2));

        var item = Assert.Single(DiscoveredRecipeService.Convert([RingGridAs("NEW_SWORD", Now), good], RingNames, neu));

        Assert.Equal(["IRON_INGOT:2"], item.recipes[0].inputs);
        Assert.Empty(DiscoveredRecipeService.Convert([RingGridAs("NEW_SWORD", Now)], RingNames, neu));
    }

    [Fact]
    public void Convert_GridInNeuRecipesListIsMatchedToo()
    {
        var ring = BatPersonRing();
        ring.recipes = [new NewRecipe { type = "crafting", A1 = ring.recipe.A1, A2 = ring.recipe.A2, A3 = ring.recipe.A3,
            B1 = ring.recipe.B1, B2 = ring.recipe.B2, B3 = ring.recipe.B3, C1 = ring.recipe.C1, C2 = ring.recipe.C2, C3 = ring.recipe.C3 }];
        ring.recipe = null;

        Assert.Empty(DiscoveredRecipeService.Convert([RingGridAs("NEW_SWORD", Now)], RingNames, new NeuCatalog([ring], [])));
    }

    [Fact]
    public void Convert_SkipsItemsNeuKnowsWithoutRecipe_KeepsNewItems()
    {
        // live 2026-12-08: NEU's 0.28 update removed the LIGHT_BAIT recipe, a capture from before 0.28 brought it back
        var names = new Dictionary<string, string>
        {
            ["LIGHT_BAIT"] = "Legendary Bait", ["PRISMARINE_CRYSTALS"] = "p", ["RAW_FISH"] = "f", ["IRON_ENGINE"] = "i", ["IRON_INGOT"] = "i"
        };
        var neu = new NeuCatalog([], ["LIGHT_BAIT", "RAW_FISH"]);
        var recipes = new[]
        {
            Discovered("LIGHT_BAIT", null, 1, ("PRISMARINE_CRYSTALS", 2), ("RAW_FISH", 1)),
            Discovered("IRON_ENGINE", null, 1, ("IRON_INGOT", 9))
        };

        var item = Assert.Single(DiscoveredRecipeService.Convert(recipes, names, neu));

        Assert.Equal("IRON_ENGINE", item.internalname);
    }

    [Fact]
    public void GridSignature_KeepsShapeButNotPosition()
    {
        var bait = new Coflnet.Sky.Crafts.Models.Recipe { B1 = "INK_SACK:1", B2 = "RAW_FISH" };
        var shifted = new Coflnet.Sky.Crafts.Models.Recipe { C2 = "INK_SACK:1", C3 = "RAW_FISH:1", A1 = " " };
        var vertical = new Coflnet.Sky.Crafts.Models.Recipe { A1 = "INK_SACK:1", B1 = "RAW_FISH:1" };

        Assert.Equal(NeuCatalog.GridSignature(bait), NeuCatalog.GridSignature(shifted));
        Assert.NotEqual(NeuCatalog.GridSignature(bait), NeuCatalog.GridSignature(vertical));
        Assert.Null(NeuCatalog.GridSignature(new Coflnet.Sky.Crafts.Models.Recipe()));
    }

    [Fact]
    public async Task Refresh_FailureKeepsLastGoodData()
    {
        var api = Substitute.For<IItemsApi>();
        var service = NewService(api);
        api.ApiItemsRecipeGetAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([Engine()]);
        Assert.True(await service.RefreshAsync(NeuCatalog.Empty));
        var good = service.Current;

        api.ApiItemsRecipeGetAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns<List<Recipe>>(_ => throw new InvalidOperationException("unreachable"));
        Assert.False(await service.RefreshAsync(NeuCatalog.Empty));

        Assert.Same(good, service.Current);
        Assert.Single(service.Current);
    }

    [Fact]
    public async Task Refresh_ReplacesDataOnSuccess()
    {
        var api = Substitute.For<IItemsApi>();
        var service = NewService(api);
        api.ApiItemsRecipeGetAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([Engine()]);
        await service.RefreshAsync(NeuCatalog.Empty);
        var first = service.Current;

        api.ApiItemsRecipeGetAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([Engine(), Discovered("IRON_ENGINE", null, 1, ("IRON_INGOT", 9))]);
        await service.RefreshAsync(NeuCatalog.Empty);

        Assert.Single(first);
        Assert.Equal(2, service.Current.Count);
    }

    [Fact]
    public async Task Updater_PublishesMergedRecipesAndSurvivesUnreachableApi()
    {
        var api = Substitute.For<IItemsApi>();
        api.ApiItemsRecipeGetAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns<List<Recipe>>(_ => throw new InvalidOperationException("unreachable"));
        var discovered = NewService(api);
        var updater = new UpdaterService(null!, null!, NullLogger<UpdaterService>.Instance,
            null!, null!, null!, null!, null!, null!, null!, discovered);
        var neu = new List<ItemData> { new() { internalname = "NEU_ITEM" } };

        var combined = await updater.CombineWithDiscovered(neu);

        Assert.Single(combined);
        Assert.Contains("NEU_ITEM", updater.Recipes.Keys);

        api.ApiItemsRecipeGetAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([Engine()]);
        var before = updater.Recipes;
        combined = await updater.CombineWithDiscovered(neu);

        Assert.Equal(2, combined.Count);
        Assert.NotSame(before, updater.Recipes);
        Assert.Single(before);
        Assert.Equal(DiscoveredRecipeService.SourceName, updater.GetRecipe("COPPER_ENGINE").Source);
    }

    [Fact]
    public void Convert_UsesHypixelDisplayNameAndKeepsRequirements()
    {
        var recipe = Engine();
        recipe.Requirements = ["§7Requires §aCopper Collection V§c"];

        var item = Assert.Single(Convert(recipe));

        Assert.Equal("§aCopper Engine", item.displayname);
        Assert.Equal(["§7Requires §aCopper Collection V§c"], item.Requirements);
    }

    [Fact]
    public void ApplyRequirementLines_ParsesCollectionSkillAndSlayer()
    {
        var craft = new ProfitableCraft();

        RequirementService.ApplyRequirementLines(craft,
            ["§7Requires §aCopper Collection V§c", "§7Requires §aFarming Skill 5§c", "§cRequires §6Zombie Slayer 3"]);

        Assert.Equal("Copper", craft.ReqCollection.Name);
        Assert.Equal(5, craft.ReqCollection.Level);
        Assert.Equal("Farming", craft.ReqSkill.Name);
        Assert.Equal(5, craft.ReqSkill.Level);
        Assert.Equal(("Zombie", 3), (craft.ReqSlayer.Name, craft.ReqSlayer.Level));
    }

    [Fact]
    public void ApplyRequirementLines_IgnoresUnparsableLines()
    {
        var craft = new ProfitableCraft();

        RequirementService.ApplyRequirementLines(craft, ["Requires something odd", "Collection ?"]);

        Assert.Null(craft.ReqCollection);
        Assert.Null(craft.ReqSkill);
    }

    [Fact]
    public void Convert_NormalisesColonVariantTags()
    {
        var names = new Dictionary<string, string> { ["WOOD"] = "Wood", ["WOOD_AXE"] = "Axe" };
        var recipe = Discovered("WOOD:2", null, 4, ("WOOD:1", 1));

        var item = Assert.Single(DiscoveredRecipeService.Convert([recipe], names, NeuCatalog.Empty));

        Assert.Equal("WOOD-2", item.internalname);
        Assert.Equal(["WOOD-1:1"], item.recipes[0].inputs);
        Assert.Equal("WOOD-1:1", item.recipes[0].A1);
    }

    [Fact]
    public void Convert_VariantAndPlainTagOfSameItemAreOneRecipe()
    {
        var older = Discovered("WOOD:2", Now.AddDays(-1), 1, ("A", 1));
        var newer = Discovered("WOOD-2", Now, 1, ("A", 2));
        var names = new Dictionary<string, string> { ["WOOD"] = "Wood", ["A"] = "a" };

        var item = Assert.Single(DiscoveredRecipeService.Convert([older, newer], names, NeuCatalog.Empty));

        Assert.Equal(["A:2"], item.recipes[0].inputs);
    }

    [Fact]
    public void Convert_NeuTagsCountAsKnownIngredients()
    {
        var recipe = Discovered("IRON_ENGINE", null, 1, ("NEU_ONLY_ITEM", 1));

        Assert.Empty(Convert(recipe));
        Assert.Single(DiscoveredRecipeService.Convert([recipe], Names, new NeuCatalog([], ["NEU_ONLY_ITEM"])));
    }

    [Fact]
    public void Candidates_SumRepeatedTagAcrossSlotsAndKeepYield()
    {
        var item = Assert.Single(Convert(Discovered("COPPER_ENGINE", null, 3, ("COPPER", 32), ("COPPER", 32), ("IRON_INGOT", 1))));
        var calculator = new CalculatorService(Substitute.For<IConfiguration>(), Substitute.For<IItemsApi>());

        var candidate = Assert.Single(calculator.EnumerateRecipeCandidates(item));

        Assert.Equal(3, candidate.yield);
        Assert.Equal(64, candidate.ingredients.Single(i => i.ItemId == "COPPER").Count);
        Assert.Equal(1, candidate.ingredients.Single(i => i.ItemId == "IRON_INGOT").Count);
    }

    [Fact]
    public void RecipeSource_DiscoveredItemIsOnlyUsableAsRoot()
    {
        var forged = Assert.Single(Convert(Discovered("REVENANT_FLESH", null, 1, ("ROTTEN_FLESH", 1))));
        var lookup = new Dictionary<string, ItemData> { [forged.internalname] = forged };
        var calculator = new CalculatorService(Substitute.For<IConfiguration>(), Substitute.For<IItemsApi>());

        var asSubRecipe = new CalculatorService.RecipeSource(calculator, lookup, "SOME_NEU_CRAFT");
        var asRoot = new CalculatorService.RecipeSource(calculator, lookup, "REVENANT_FLESH");

        Assert.False(asSubRecipe.TryGetRecipes("REVENANT_FLESH", out _));
        Assert.True(asRoot.TryGetRecipes("REVENANT_FLESH", out var recipes));
        Assert.Single(recipes);
    }

    [Fact]
    public void RecipeSource_NeuItemStaysUsableAsSubRecipe()
    {
        var neu = new ItemData { internalname = "NEU_PART", recipe = new Coflnet.Sky.Crafts.Models.Recipe { A1 = "COPPER:1", count = 1 } };
        var calculator = new CalculatorService(Substitute.For<IConfiguration>(), Substitute.For<IItemsApi>());
        var source = new CalculatorService.RecipeSource(calculator, new() { ["NEU_PART"] = neu }, "OTHER");

        Assert.True(source.TryGetRecipes("NEU_PART", out _));
    }

    [Theory]
    [InlineData(5, 100, true)]
    [InlineData(10, 100, false)]
    [InlineData(50, 100, false)]
    [InlineData(1, 0, false)]
    public void ImplausibleMargin_OnlyDropsDiscoveredCrafts(double cost, double sell, bool dropped)
    {
        var discovered = new ItemData { Source = DiscoveredRecipeService.SourceName };
        var neu = new ItemData();
        var craft = new ProfitableCraft { CraftCost = cost, SellPrice = sell };

        Assert.Equal(dropped, UpdaterService.IsImplausibleDiscovered(discovered, craft));
        Assert.False(UpdaterService.IsImplausibleDiscovered(neu, craft));
    }

    [Fact]
    public void RemoveStaleDiscoveredCrafts_KeepsNeuAndStillDiscovered()
    {
        var updater = new UpdaterService(null!, null!, NullLogger<UpdaterService>.Instance,
            null!, null!, null!, null!, null!, null!, null!);
        updater.Crafts["GONE"] = new ProfitableCraft { ItemId = "GONE", Source = DiscoveredRecipeService.SourceName };
        updater.Crafts["NOW_NEU"] = new ProfitableCraft { ItemId = "NOW_NEU", Source = DiscoveredRecipeService.SourceName };
        updater.Crafts["STILL"] = new ProfitableCraft { ItemId = "STILL", Source = DiscoveredRecipeService.SourceName };
        updater.Crafts["NEU"] = new ProfitableCraft { ItemId = "NEU" };

        updater.RemoveStaleDiscoveredCrafts(new Dictionary<string, ItemData>
        {
            ["NOW_NEU"] = new ItemData(),
            ["STILL"] = new ItemData { Source = DiscoveredRecipeService.SourceName },
        });

        Assert.Equal(["NEU", "STILL"], updater.Crafts.Keys.Order());
    }

    [Fact]
    public async Task Refresh_AcceptsItemReleasedAfterFirstRefresh()
    {
        var api = Substitute.For<IItemsApi>();
        api.ApiItemsRecipeGetAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([Engine()]);
        var released = false;
        var provider = new HypixelItemNameProvider(() => Task.FromResult<IReadOnlyDictionary<string, string>>(
            released ? Names : Names.Where(n => n.Key != "COPPER_ENGINE").ToDictionary(n => n.Key, n => n.Value)),
            NullLogger<HypixelItemNameProvider>.Instance);
        var service = new DiscoveredRecipeService(api, NullLogger<DiscoveredRecipeService>.Instance, provider.GetAsync);

        await service.RefreshAsync(NeuCatalog.Empty);
        Assert.Empty(service.Current);
        released = true;
        await service.RefreshAsync(NeuCatalog.Empty);

        Assert.Equal("COPPER_ENGINE", Assert.Single(service.Current).internalname);
    }

    [Fact]
    public async Task NameProvider_FailedReloadKeepsPreviousList()
    {
        var fail = false;
        var provider = new HypixelItemNameProvider(() => fail
            ? throw new InvalidOperationException("down")
            : Task.FromResult(Names), NullLogger<HypixelItemNameProvider>.Instance);
        var first = await provider.GetAsync();

        fail = true;
        var second = await provider.GetAsync();

        Assert.Same(first, second);
    }

    [Fact]
    public async Task NameProvider_FailureWithoutPreviousListThrows()
    {
        var provider = new HypixelItemNameProvider(() => Task.FromResult<IReadOnlyDictionary<string, string>>(null),
            NullLogger<HypixelItemNameProvider>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(provider.GetAsync);
    }

    [Fact]
    public async Task NameProvider_FailingFetchReturnsLastGoodWithoutRetrying()
    {
        var calls = 0;
        var fail = false;
        var provider = new HypixelItemNameProvider(() =>
        {
            calls++;
            return fail ? throw new InvalidOperationException("down") : Task.FromResult(Names);
        }, NullLogger<HypixelItemNameProvider>.Instance);
        await provider.GetAsync();
        fail = true;

        await provider.GetAsync();
        await Task.Delay(100);

        Assert.Equal(2, calls); // one attempt per call, nothing keeps retrying in the background
    }

    [Fact]
    public async Task NameProvider_ReadsIdAndNameFromHypixelJson()
    {
        var json = "{\"success\":true,\"items\":[{\"id\":\"COPPER_ENGINE\",\"name\":\"Copper Engine\",\"tier\":\"RARE\"},{\"name\":\"no id\"}]}";
        using var stream = new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));

        var names = await HypixelItemNameProvider.ReadNames(stream);

        Assert.Equal("Copper Engine", Assert.Single(names).Value);
    }
}
