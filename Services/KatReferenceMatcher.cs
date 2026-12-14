using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Coflnet.Sky.Api.Client.Model;
using PriceLookup = Coflnet.Sky.Sniper.Client.Model.PriceLookup;
using ReferencePrice = Coflnet.Sky.Sniper.Client.Model.ReferencePrice;

namespace Coflnet.Sky.Crafts.Services;

internal class KatReferenceMatcher(PriceLookup dump, Tier target)
{
    // SkySniper bucket 0 spans all EXP below 1M for non-dragon pets, so matches can span many levels.
    private static readonly string[] Buckets = ["0", "0.3", "0.6", "1", "2", "3", "4", "5", "6", "7"];
    private readonly ILookup<int, Choice> listings = Listings(dump, target)
        .ToLookup(l => l.Bucket, l => l.Choice);

    private static bool IsDragon(string tag) => tag is "PET_GOLDEN_DRAGON" or "PET_JADE_DRAGON" or "PET_ROSE_DRAGON";

    // SkySniper/Services/SniperService.cs: NormalizeData, HighExp and NormalizeNumberTo.
    // The integer multiplier and inclusive 2.5M boundary are intentional.
    internal static string Bucket(long exp, string tag, Tier rarity)
    {
        var dragon = IsDragon(tag);
        if (!dragon)
            exp = Math.Min(exp, MaxLevelExp(rarity));
        const int group = 4_225_538;
        const int dragonGroup = 30_036_483;
        var multiplier = dragon ? dragonGroup * 7 / (group * 6) : 1;
        if (exp >= 1_000_000 * multiplier && exp <= 2_500_000 * multiplier)
            return "0.3";
        if (exp > 2_500_000 * multiplier && exp < group * multiplier)
            return "0.6";
        return Math.Min(exp / (dragon ? dragonGroup : group), dragon ? 7 : 6).ToString(CultureInfo.InvariantCulture);
    }

    // SkySniper/Models/AuctionKey.cs:359 joins enchants, reforge, [key, value] pairs, tier and count.
    private static IEnumerable<(int Bucket, Choice Choice)> Listings(PriceLookup dump, Tier target)
    {
        const string modifier = @"\[[^,\[\]]+, [^\[\]]*\]";
        const string petKey = $@"^\S* \w+ (?:{modifier},)*\[exp, ([\d.]+)\](?:,{modifier})* (\w+) \d+\z";
        // SkySniper's GetDay counts UTC days from September 25, 2021.
        var today = (DateTime.UtcNow - new DateTime(2021, 9, 25)).Days;
        foreach (var (key, auctions) in dump?.Lookup ?? [])
        {
            if (auctions?.Lbins is not { Count: > 0 } || key.Contains("[skin, ")
                || key.Contains("[petItem, TIER_BOOST]", StringComparison.OrdinalIgnoreCase))
                continue;
            var match = Regex.Match(key, petKey);
            var bucket = Array.IndexOf(Buckets, match.Groups[1].Value);
            if (bucket < 0 || match.Groups[2].Value != target.ToString())
                continue;
            // The dump only gives the UTC end day. SkySniper.ProcessLbins encodes the listing start
            // in SellTime, so a same-day expiry is indistinguishable until the listing disappears.
            var liveListings = auctions.Lbins.Where(l => l is { Price: > 1 } && l.Day >= today);
            // A lone BIN can cap another valuation even when it cannot establish one.
            var supported = auctions.Price > 0 || liveListings.Select(l => l.AuctionId).Distinct().Skip(1).Any();
            var ceiling = auctions.Price > 0 ? auctions.Price : long.MaxValue;
            foreach (var listing in liveListings)
                yield return (bucket, new(listing, Math.Min(listing.Price, ceiling), supported));
        }
    }

    internal record Choice(ReferencePrice Listing, long Price, bool Supported, bool LowerExp = false);

    internal Choice Choose(SaveAuction input)
    {
        if (Exp(input) is not long exp)
            return null;
        var bucket = Array.IndexOf(Buckets, Bucket(exp, input.Tag, target));
        // Scanning upwards keeps the closest listing on ties. Overflow EXP is equivalent only at level 100.
        var candidates = Enumerable.Range(bucket, Buckets.Length - bucket).SelectMany(i => listings[i]);
        var best = candidates.MinBy(l => l.Price);
        var maxed = !IsDragon(input.Tag) && exp >= MaxLevelExp(target);
        if ((maxed ? candidates : listings[bucket]).Any(l => l.Supported))
            return best;

        var lower = listings[bucket - 1];
        if (!lower.Where(l => l.Supported).Select(l => l.Listing.AuctionId).Distinct().Skip(1).Any())
            return null;
        var fallback = lower.MinBy(l => l.Price);
        return (best?.Price < fallback.Price ? best : fallback) with { LowerExp = true };
    }

    /// <summary>Total exp to reach Lvl 100 (pet_levels of the NEU repo, also used by the PetLevel auction filter)</summary>
    private static long MaxLevelExp(Tier rarity) => rarity switch
    {
        Tier.COMMON => 5_624_785,
        Tier.UNCOMMON => 8_644_220,
        Tier.RARE => 12_626_665,
        Tier.EPIC => 18_608_500,
        _ => 25_353_230
    };

    internal static long? Exp(SaveAuction auction)
    {
        if (auction?.FlatNbt == null || !auction.FlatNbt.TryGetValue("exp", out var raw))
            return null;
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var exp) || !double.IsFinite(exp) || exp < 0)
            return null;
        return (long)exp;
    }
}
