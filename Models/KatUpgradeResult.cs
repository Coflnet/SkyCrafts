namespace Coflnet.Sky.Crafts.Models;

/// <summary>
/// Represents a "Kat flip"
/// </summary>
public class KatUpgradeResult
{
    public KatUpgradeCost CoreData { get; set; }
    public string OriginAuction { get; set; }
    public double MaterialCost { get; set; }
    public double UpgradeCost { get; set; }
    public double Profit { get; set; }
    public Api.Client.Model.Tier TargetRarity { get; set; }
    /// <summary>
    /// SkyApi auction identifier of the reference BIN. Null for cost-only entries, which have zero profit.
    /// </summary>
    public string ReferenceAuction { get; set; }
    public long PurchaseCost { get; set; }
    public string OriginAuctionName { get; set; }
    /// <summary>
    /// Pricing required two listings in the adjacent lower EXP bucket, even if a higher listing capped the price.
    /// </summary>
    public bool LowerExpReference { get; set; }
}
