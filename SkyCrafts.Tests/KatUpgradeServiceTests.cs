using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Crafts.Controllers;
using Coflnet.Sky.Crafts.Services;
using Coflnet.Sky.Api.Client.Model;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json;

namespace SkyCrafts.Tests;

public class KatUpgradeServiceTests
{
    [Fact]
    public void NbtData_DeserializesArbitraryValues()
    {
        var nbt = JsonConvert.DeserializeObject<NbtData>(
            """{"data":{"petInfo":"{\"type\":\"HORSE\"}","exp":123.4}}""");

        Assert.Equal("""{"type":"HORSE"}""", nbt!.Data["petInfo"]);
    }

    [Fact]
    public async Task RawKatDataReturnsEnderDragonBaseCostAndMaterials()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["API_BASE_URL"] = "https://sky.coflnet.com" })
            .Build();
        var service = new KatUpgradeService(configuration, NullLogger<KatUpgradeService>.Instance);
        var controller = new KatController(NullLogger<KatController>.Instance, service);

        var upgrade = Assert.Single(await controller.GetUpgradeData(), item => item.ItemTag == "PET_ENDER_DRAGON");
        Assert.Equal(400_000_000, upgrade.Cost);
        Assert.Equal("SUMMONING_EYE", upgrade.Material);
        Assert.Equal(8, upgrade.Amount);
    }

    [Theory]
    [InlineData("PET_ENDERMITE", Tier.COMMON, "ENDER_STONE", 512)]
    [InlineData("PET_SHEEP", Tier.COMMON, "MUTTON", 512)]
    [InlineData("PET_SHEEP", Tier.UNCOMMON, "ENCHANTED_MUTTON", 8)]
    [InlineData("PET_SHEEP", Tier.RARE, "ENCHANTED_MUTTON", 16)]
    [InlineData("PET_SHEEP", Tier.EPIC, "ENCHANTED_MUTTON", 32)]
    public async Task RawKatDataReturnsCorrectMaterial(string petTag, Tier baseRarity, string material, int amount)
    {
        var service = new KatUpgradeService(new ConfigurationBuilder().Build(), NullLogger<KatUpgradeService>.Instance);
        var controller = new KatController(NullLogger<KatController>.Instance, service);

        var upgrade = Assert.Single(await controller.GetUpgradeData(), item => item.ItemTag == petTag && item.BaseRarity == baseRarity);

        Assert.Equal(material, upgrade.Material);
        Assert.Equal(amount, upgrade.Amount);
    }

    [Fact]
    public async Task RawKatDataReturnsScathaBaseCosts()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["API_BASE_URL"] = "https://sky.coflnet.com" })
            .Build();
        var service = new KatUpgradeService(configuration, NullLogger<KatUpgradeService>.Instance);
        var controller = new KatController(NullLogger<KatController>.Instance, service);

        var upgrades = (await controller.GetUpgradeData()).Where(c => c.ItemTag == "PET_SCATHA").OrderBy(c => c.BaseRarity).ToList();
        Assert.All(upgrades, c => Assert.Equal("GEMSTONE_MIXTURE", c.Material));
        Assert.Equal(new[]
        {
            (Tier.COMMON, 50_000, 4, 1d),
            (Tier.UNCOMMON, 100_000, 8, 6d),
            (Tier.RARE, 250_000, 16, 24d),
            (Tier.EPIC, 500_000, 32, 168d)
        }, upgrades.Select(c => (c.BaseRarity, c.Cost, c.Amount, c.Hours)));
    }

    [Fact]
    public void VerifiedPricesApplyOnlyToTheExactRecipeWithAllIngredientsResolved()
    {
        var step = new Coflnet.Sky.Crafts.Models.KatUpgradeCost
            { Name = "Scatha", BaseRarity = Tier.RARE, Cost = 125_000_000, Material = "ENCHANTED_HARD_STONE", Amount = 64 };
        var update = new KatUpgradeService.ObservedPrice("PET_SCATHA", "RARE", 250_000, new() { ["Gemstone Mixture"] = 16 });
        var tags = new Dictionary<string, string> { ["Gemstone Mixture"] = "GEMSTONE_MIXTURE" };
        KatUpgradeService.ApplyPrices([step], [update with { BaseRarity = "EPIC" }, update with { ItemTag = "PET_BAT" },
            update with { Materials = new() { ["Gemstone Mixture"] = 16, ["Unknown"] = 1 } }], tags);
        Assert.Equal(125_000_000, step.Cost);
        Assert.Equal("ENCHANTED_HARD_STONE", step.Material);
        KatUpgradeService.ApplyPrices([step], [update], tags);
        Assert.Equal(250_000, step.Cost);
        Assert.Equal("GEMSTONE_MIXTURE", step.Material);
        Assert.Equal(16, step.Amount);
        KatUpgradeService.ApplyPrices([step], [update with { Materials = new() }], tags);
        Assert.Null(step.Material);
        Assert.Equal(0, step.Amount);
    }

    [Fact]
    public async Task RawKatDataContainsCopperGolemEngineLadder()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["API_BASE_URL"] = "https://sky.coflnet.com" })
            .Build();
        var service = new KatUpgradeService(configuration, NullLogger<KatUpgradeService>.Instance);
        var controller = new KatController(NullLogger<KatController>.Instance, service);

        var upgrades = (await controller.GetUpgradeData()).Where(c => c.ItemTag == "PET_COPPER_GOLEM").ToList();

        // wiki Copper_Golem_Pet (0.28): 5/10/15/30 minutes, one engine per step, no coins
        Assert.Equal(4, upgrades.Count);
        AssertStep(upgrades, Tier.COMMON, 5, "SMALL_COPPER_ENGINE");
        AssertStep(upgrades, Tier.UNCOMMON, 10, "MEDIUM_COPPER_ENGINE");
        AssertStep(upgrades, Tier.RARE, 15, "LARGE_COPPER_ENGINE");
        AssertStep(upgrades, Tier.EPIC, 30, "GIANT_COPPER_ENGINE");
    }

    [Fact]
    public async Task RawKatDataContainsDolphinCharmLadder()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["API_BASE_URL"] = "https://sky.coflnet.com" })
            .Build();
        var service = new KatUpgradeService(configuration, NullLogger<KatUpgradeService>.Instance);
        var controller = new KatController(NullLogger<KatController>.Instance, service);

        var upgrades = (await controller.GetUpgradeData()).Where(c => c.ItemTag == "PET_DOLPHIN").ToList();

        // 0.28 Fishing Outpost rework (wiki Dolphin_Pet staged Kat table + Dolphin_Charms): one soulbound charm per step,
        // up to Mythic. Charms have no market, so MaterialCost prices them as unavailable and no Dolphin Kat flip is shown.
        Assert.Equal(5, upgrades.Count);
        Assert.Equal(new[] { "SMALL_DOLPHIN_CHARM", "MEDIUM_DOLPHIN_CHARM", "LARGE_DOLPHIN_CHARM", "GIANT_DOLPHIN_CHARM", "MASSIVE_DOLPHIN_CHARM" },
            upgrades.OrderBy(u => u.BaseRarity).Select(u => u.Material));
        Assert.Equal(100_000, upgrades.Single(u => u.BaseRarity == Tier.LEGENDARY).Cost);
        Assert.Equal(10 / 60.0, upgrades.Single(u => u.BaseRarity == Tier.LEGENDARY).Hours, 6);
    }

    [Fact]
    public async Task RawKatDataContainsIronGolemEngineLadder()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["API_BASE_URL"] = "https://sky.coflnet.com" })
            .Build();
        var service = new KatUpgradeService(configuration, NullLogger<KatUpgradeService>.Instance);
        var controller = new KatController(NullLogger<KatController>.Instance, service);

        var all = await controller.GetUpgradeData();
        var upgrades = all.Where(c => c.ItemTag == "PET_GOLEM").ToList();

        // 0.28 renamed the Golem pet to "Iron Golem"; the tag stays PET_GOLEM (live auction "[Lvl 1] Iron Golem", 2026-12-08).
        // wiki Iron_Engines: one Iron Engine per step. The Kat times are not on the wiki yet; they mirror the Copper Golem ladder.
        Assert.Equal(4, upgrades.Count);
        AssertStep(upgrades, Tier.COMMON, 5, "SMALL_IRON_ENGINE");
        AssertStep(upgrades, Tier.UNCOMMON, 10, "MEDIUM_IRON_ENGINE");
        AssertStep(upgrades, Tier.RARE, 15, "LARGE_IRON_ENGINE");
        AssertStep(upgrades, Tier.EPIC, 30, "GIANT_IRON_ENGINE");
        Assert.DoesNotContain(all, u => u.ItemTag == "PET_IRON_GOLEM");
    }

    private static void AssertStep(List<Coflnet.Sky.Crafts.Models.KatUpgradeCost> upgrades, Tier rarity, int minutes, string engine)
    {
        var step = Assert.Single(upgrades, u => u.BaseRarity == rarity);
        Assert.Equal(minutes / 60.0, step.Hours, 6);
        Assert.Equal(0, step.Cost);
        Assert.Equal(engine, step.Material);
        Assert.Equal(1, step.Amount);
    }
}
