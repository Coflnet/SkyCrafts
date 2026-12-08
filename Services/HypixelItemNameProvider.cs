using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Coflnet.Sky.Crafts.Services;

/// <summary>
/// Item id to display name from the Hypixel item list, fetched fresh on every call. The shared
/// HypixelItemService caches the list for the process lifetime, which would hide items
/// released after the pod started. A failing reload returns the last good list.
/// </summary>
public class HypixelItemNameProvider(Func<Task<IReadOnlyDictionary<string, string>>> fetch, ILogger<HypixelItemNameProvider> logger)
{
    private const string ItemsUrl = "https://api.hypixel.net/v2/resources/skyblock/items";
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(60);
    private static readonly HttpClient Http = CreateClient();
    private IReadOnlyDictionary<string, string> lastGood;

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = FetchTimeout };
        // same identification as dev's HypixelItemService
        client.DefaultRequestHeaders.UserAgent.ParseAdd("sky-us.coflnet.com/1.0 (hypixel item loader)");
        return client;
    }

    /// <summary>Creates a provider that downloads the list from the Hypixel api on every call.</summary>
    public static HypixelItemNameProvider FromHypixel(ILoggerFactory loggerFactory)
    {
        return new HypixelItemNameProvider(FetchFresh, loggerFactory.CreateLogger<HypixelItemNameProvider>());
    }

    public async Task<IReadOnlyDictionary<string, string>> GetAsync()
    {
        try
        {
            var names = await fetch().WaitAsync(FetchTimeout);
            if (names == null || names.Count == 0)
                throw new InvalidOperationException("Hypixel item list is empty");
            lastGood = names;
            return names;
        }
        catch (Exception e) when (lastGood != null)
        {
            logger.LogWarning(e, "Could not reload the Hypixel item list, keeping the previous {Count} items", lastGood.Count);
            return lastGood;
        }
    }

    /// <summary>Single attempt, bounded by the client timeout, so a Hypixel outage never leaves background retries behind.</summary>
    internal static async Task<IReadOnlyDictionary<string, string>> FetchFresh()
    {
        await using var stream = await Http.GetStreamAsync(ItemsUrl);
        return await ReadNames(stream);
    }

    internal static async Task<IReadOnlyDictionary<string, string>> ReadNames(System.IO.Stream stream)
    {
        var root = await JsonSerializer.DeserializeAsync<ItemList>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        return (root?.Items ?? [])
            .Where(i => !string.IsNullOrEmpty(i.Id))
            .GroupBy(i => i.Id)
            .ToDictionary(g => g.Key, g => g.First().Name);
    }

    private class ItemList
    {
        public List<ListedItem> Items { get; set; }
    }

    private class ListedItem
    {
        public string Id { get; set; }
        public string Name { get; set; }
    }
}
