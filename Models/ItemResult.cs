using System;
using System.Collections.Generic;

namespace Coflnet.Sky.Crafts.Models
{
    public class ProfitableCraft
    {
        public string ItemId { get; set; }
        public string ItemName { get; set; }
        public double SellPrice { get; set; }
        public double CraftCost { get; set; }
        public double BuyOrderCraftCost { get; set; }
        /// <summary>Forge-time premium coins included in <see cref="CraftCost"/> (own forge step plus nested crafts); subtract for real coins.</summary>
        public double ForgeTimeCost { get; set; }
        public IEnumerable<Ingredient> Ingredients { get; set; }
        public RequiredCollection ReqCollection { get; set; }
        public RequiredCollection ReqSlayer { get; set; }
        public RequiredSkill ReqSkill { get; set; }
        public string Type { get; set; }
        /// <summary>Where the recipe comes from: null for NEU, "discovered" for recipes seen from players in-game (unverified).</summary>
        public string Source { get; set; }
        public double Volume { get; set; }
        public float Median { get; set; }
        /// <summary>True when the chosen recipe needs an ingredient that can not be obtained (cost is a sentinel). Not serialized.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        [Newtonsoft.Json.JsonIgnore]
        public bool Unobtainable { get; set; }
        public DateTime LastUpdated { get; set; } = DateTime.UtcNow;
    }

    public class RequiredSkill
    {
        public string Name { get; set; }
        public int Level { get; set; }
    }
}
