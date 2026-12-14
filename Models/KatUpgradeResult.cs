namespace Coflnet.Sky.Crafts.Models
{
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
        /// The listing that prices the upgraded pet. Null when none could, then the entry only carries the recipe's costs
        /// and <see cref="Profit"/> is 0
        /// </summary>
        public string ReferenceAuction { get; set; }
        public long PurchaseCost { get; set; }
        public string OriginAuctionName { get; set; }
        /// <summary>
        /// No listing with comparable exp existed, so <see cref="ReferenceAuction"/> is a listing with less exp than the
        /// upgraded pet (or a cheaper one with more exp) and <see cref="Profit"/> is understated
        /// </summary>
        public bool LowerExpReference { get; set; }
    }
}
