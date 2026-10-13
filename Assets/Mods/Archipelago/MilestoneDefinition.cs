using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace ArchipelagoIntegration
{
    /// <summary>
    /// Definition of a single milestone, parsed from slot_data.
    /// </summary>
    public class MilestoneDefinition
    {
        public string Name;        // "Population: Reach 15 Beavers"
        public long   LocationId;  // AP location ID
        public string Type;        // "population", "wellbeing", "survival", "wonder", "resource"
        public int    Threshold;   // numeric threshold (10, 5, 1, etc.)
        public string GoodId;      // game GoodId string for resource milestones (e.g. "Log", "MetalBlock")

        // The milestone's logic from slot_data "requires": every group must be met,
        // a group by any one alternative, an alternative by every blueprint in it.
        // Null when unknown (APWorld before 0.1.1).
        public List<List<List<string>>> Requires;
    }

    /// <summary>
    /// Evaluates a milestone's slot_data requirement against the received items.
    /// No game or Unity dependencies so it can be tested standalone.
    /// </summary>
    public static class MilestoneLogic
    {
        /// <summary>True or false when the requirement is known, null otherwise.</summary>
        public static bool? IsInLogic(List<List<List<string>>> requires, ICollection<string> receivedItems)
        {
            if (requires == null) return null;
            return requires.All(group => group.Any(alternative =>
                alternative.All(building => receivedItems.Contains($"Blueprint: {building}"))));
        }

        // Save format for Requires: groups joined by "&", alternatives by "|",
        // blueprints by "+". "*" is an empty requirement, "" an unknown one.
        public static string EncodeRequires(List<List<List<string>>> requires)
        {
            if (requires == null) return "";
            if (requires.Count == 0) return "*";
            return string.Join("&", requires.Select(group =>
                string.Join("|", group.Select(alternative => string.Join("+", alternative)))));
        }

        public static List<List<List<string>>> DecodeRequires(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return null;
            if (raw == "*") return new List<List<List<string>>>();
            return raw.Split('&')
                .Select(group => group.Split('|')
                    .Select(alternative => alternative.Split('+').ToList())
                    .ToList())
                .ToList();
        }
    }

    /// <summary>
    /// Pure helpers for milestone GoodIds and the compact save format.
    /// No game or Unity dependencies so they can be tested standalone.
    /// </summary>
    public static class MilestoneCodec
    {
        // Mirrors _RESOURCE_GOOD_IDS in the APWorld (__init__.py). Used when a
        // milestone arrives without a good_id, e.g. from saves written before the
        // save format stored GoodId. Ids checked against 1.1 Goods blueprints.
        private static readonly Dictionary<string, string> ResourceGoodIds = new()
        {
            { "Logs",              "Log" },
            { "Planks",            "Plank" },
            { "Gears",             "Gear" },
            { "Bread",             "Bread" },
            { "Metal Blocks",      "MetalBlock" },
            { "Treated Planks",    "TreatedPlank" },
            { "Scrap Metal",       "ScrapMetal" },
            { "Pine Resin",        "PineResin" },
            { "Water",             "Water" },
            { "Berries",           "Berries" },
            { "Extract",           "Extract" },
            { "Explosives",        "Explosives" },
            { "Paper",             "Paper" },
            { "Grilled Potatoes",  "GrilledPotato" },
            { "Cattail Crackers",  "CattailCracker" },
            { "Maple Pastries",    "MaplePastry" },
            { "Books",             "Book" },
            { "Biofuel",           "Biofuel" },
            { "Antidote",          "Antidote" },
            { "Corn Rations",      "CornRation" },
            { "Fermented Cassava", "FermentedCassava" },
            { "Eggplant Rations",  "EggplantRation" },
            { "Fermented Soybean", "FermentedSoybean" },
            { "Kohlrabi",          "Kohlrabi" },
            { "Mangrove Fruit",    "MangroveFruit" },
            { "Metal Parts",       "MetalPart" },
            { "Coffee",            "Coffee" },
            { "Grease",            "Grease" },
            { "Carrots",           "Carrot" },
            { "Sunflower Seeds",   "SunflowerSeeds" },
            { "Grilled Chestnuts", "GrilledChestnut" },
            { "Grilled Spadderdock", "GrilledSpadderdock" },
            { "Fermented Mushroom", "FermentedMushroom" },
            { "Algae Rations",     "AlgaeRation" },
        };

        private static readonly Regex ReachPattern = new(@"Reach \d+ (.+)$");

        /// <summary>
        /// Returns the GoodId for a resource milestone name such as
        /// "Resource: Reach 500 Planks", or "" if the name is not a known resource milestone.
        /// </summary>
        public static string GoodIdFromName(string name)
        {
            if (string.IsNullOrEmpty(name) || !name.StartsWith("Resource:"))
                return "";
            var match = ReachPattern.Match(name);
            if (!match.Success)
                return "";
            return ResourceGoodIds.TryGetValue(match.Groups[1].Value, out var goodId) ? goodId : "";
        }

        /// <summary>Keeps a provided GoodId; otherwise derives it from the milestone name.</summary>
        public static string ResolveGoodId(string name, string goodId) =>
            string.IsNullOrEmpty(goodId) ? GoodIdFromName(name) : goodId;

        // -----------------------------------------------------------------
        // Compact save format
        // Format per milestone: "Name,LocationId,Type,Threshold,GoodId,Requires"
        // Milestones separated by ";". Older saves omit GoodId (4 fields) or
        // Requires (5 fields).
        // -----------------------------------------------------------------

        public static string Serialize(List<MilestoneDefinition> milestones)
        {
            return string.Join(";", milestones.Select(m =>
                $"{m.Name},{m.LocationId},{m.Type},{m.Threshold},{m.GoodId ?? ""}," +
                MilestoneLogic.EncodeRequires(m.Requires)));
        }

        public static List<MilestoneDefinition> Deserialize(string raw)
        {
            var result = new List<MilestoneDefinition>();
            foreach (var entry in raw.Split(';'))
            {
                var parts = entry.Split(',');
                if (parts.Length < 4) continue;
                var name = parts[0];
                result.Add(new MilestoneDefinition
                {
                    Name = name,
                    LocationId = long.Parse(parts[1]),
                    Type = parts[2],
                    Threshold = int.Parse(parts[3]),
                    GoodId = ResolveGoodId(name, parts.Length > 4 ? parts[4] : ""),
                    Requires = MilestoneLogic.DecodeRequires(parts.Length > 5 ? parts[5] : ""),
                });
            }
            return result;
        }
    }
}
