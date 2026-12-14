using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Coflnet.Sky.Api.Client.Model;

namespace Coflnet.Sky.Crafts.Services;

/// <summary>
/// Picks the resale reference for a Kat upgrade. Kat keeps the pet's exp, so the upgraded pet has the input's exp at the
/// next rarity (which is a lower level there). A target rarity listing only tells what the upgraded pet sells for if its
/// exp is close to that; the cheapest listing of any level priced Lvl 1 pets like Lvl 79 ones.
/// In levels at the target rarity the range is about ten levels below to one level above the upgraded pet.
/// </summary>
public static class KatReferenceMatcher
{
    /// <summary>A reference may have at most this many percent more exp than the upgraded pet (plus <see cref="ExpSlackAbove"/>)</summary>
    public const long MaxExpAbovePercent = 10;
    /// <summary>Allowance above for low level pets: about the first two levels at Legendary, five at Uncommon</summary>
    public const long ExpSlackAbove = 1_000;
    /// <summary>A reference needs at least this many percent of the upgraded pet's exp (minus <see cref="ExpSlackBelow"/>)</summary>
    public const long MinExpPercent = 50;
    /// <summary>Allowance below: low levels (about the first 10 at Legendary, 20 at Uncommon) sell like Lvl 1, so they stay comparable</summary>
    public const long ExpSlackBelow = 10_000;

    /// <summary>Inclusive exp range of listings comparable to an upgraded pet</summary>
    public readonly record struct ExpRange(long Min, long Max)
    {
        public bool Contains(long exp) => exp >= Min && exp <= Max;
    }

    /// <summary>
    /// Listings comparable to a pet with <paramref name="exp"/> at <paramref name="rarity"/>.
    /// Exp beyond Lvl 100 adds no value, so it is capped there and every maxed listing counts as comparable to a maxed pet.
    /// </summary>
    public static ExpRange ComparableRange(long exp, Tier rarity)
    {
        var maxLevelExp = MaxLevelExp(rarity);
        var capped = Math.Min(exp, maxLevelExp);
        var min = Math.Max(0, capped * MinExpPercent / 100 - ExpSlackBelow);
        var max = capped + capped * MaxExpAbovePercent / 100 + ExpSlackAbove;
        return new(min, max >= maxLevelExp ? long.MaxValue : max);
    }

    /// <summary>Total exp to reach Lvl 100 (pet_levels of the NEU repo, also used by the PetLevel auction filter)</summary>
    public static long MaxLevelExp(Tier rarity) => rarity switch
    {
        Tier.COMMON => 5_624_785,
        Tier.UNCOMMON => 8_644_220,
        Tier.RARE => 12_626_665,
        Tier.EPIC => 18_608_500,
        _ => 25_353_230 // Legendary and above level the same
    };

    /// <summary>The pet exp from the flattened nbt, null when the auction carries none</summary>
    public static long? Exp(SaveAuction auction)
    {
        if (auction?.FlatNbt == null || !auction.FlatNbt.TryGetValue("exp", out var raw))
            return null;
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var exp) || !double.IsFinite(exp) || exp < 0)
            return null;
        return (long)exp;
    }

    /// <summary>The listing that prices the upgraded pet; <paramref name="LowerExp"/> when no comparable listing existed</summary>
    public sealed record Choice(SaveAuction Listing, bool LowerExp);

    /// <summary>
    /// The resale reference among <paramref name="listings"/>, null when no listing (without skin) is usable.
    /// With a comparable listing (exp within <paramref name="range"/>) the price is the cheapest listing that is comparable
    /// or has more exp: nobody pays more for the upgraded pet than for one with more exp.
    /// Without one the upgraded pet is worth at least a lower exp pet, so a listing below the range prices it (understating
    /// it, see <see cref="LowerExpPrice"/>). Listings above the range alone never price a pet, they only cap that price.
    /// Skinned listings are no reference: a skin can be worth more than the pet (live: Lvl 100 Rabbit with skin at 450M, without 11M).
    /// </summary>
    public static Choice Choose(IEnumerable<SaveAuction> listings, ExpRange range)
    {
        var usable = (listings ?? []).Where(l => !HasSkin(l) && Exp(l) != null).DistinctBy(l => l.Uuid).ToList();
        var enoughExp = usable.Where(l => Exp(l) >= range.Min)
            .OrderBy(l => l.StartingBid).ThenBy(l => IsComparable(l, range) ? 0 : 1).ToList();
        if (enoughExp.Any(l => IsComparable(l, range)))
            return new(enoughExp[0], false);
        var lower = LowerExpPrice(usable, range.Min);
        if (lower == null)
            return null;
        var dominating = enoughExp.FirstOrDefault();
        return new(dominating?.StartingBid < lower.StartingBid ? dominating : lower, true);
    }

    /// <summary>Whether <paramref name="listings"/> contain a usable listing within <paramref name="range"/></summary>
    public static bool HasComparable(IEnumerable<SaveAuction> listings, ExpRange range) =>
        (listings ?? []).Any(l => !HasSkin(l) && IsComparable(l, range));

    /// <summary>
    /// The listing below <paramref name="minExp"/> that is a lower bound for the upgraded pet. At least two listings close to
    /// the highest exp one (within the upward tolerance) confirm each other, the cheapest of them prices it. A single one
    /// may be a stale outlier (a Lvl 72 at 30M next to Lvl 1s at 3M), so then the cheapest listing below the range does.
    /// </summary>
    private static SaveAuction LowerExpPrice(List<SaveAuction> usable, long minExp)
    {
        var below = usable.Where(l => Exp(l) < minExp).ToList();
        if (below.Count == 0)
            return null;
        var highest = below.Max(l => Exp(l).Value);
        var closeTo = highest - highest * MaxExpAbovePercent / 100 - ExpSlackAbove;
        var close = below.Where(l => Exp(l) >= closeTo).ToList();
        return (close.Count >= 2 ? close : below).MinBy(l => l.StartingBid);
    }

    private static bool IsComparable(SaveAuction listing, ExpRange range) => Exp(listing) is long exp && range.Contains(exp);

    private static bool HasSkin(SaveAuction listing) =>
        listing.FlatNbt?.TryGetValue("skin", out var skin) == true && !string.IsNullOrEmpty(skin);
}
