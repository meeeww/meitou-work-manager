using Meitou.Data;
using Meitou.Data.Fcs;
using Meitou.Simulation.Items;

namespace WorkManager;

// Which items feed people: food itself, and everything that can be turned into food, however many steps it takes (wheat, flour, bread). Read from
// the game's recipes, so crops from other mods count too, and names and languages don't matter
static class FoodChain
{
    public static IReadOnlySet<string> Items(GameDatabase db)
    {
        var makes = new Dictionary<string, List<string>>(StringComparer.Ordinal);   // what each item is an ingredient of
        void Recipe(IEnumerable<string> from, string to)
        {
            foreach (string item in from)
            {
                if (!makes.TryGetValue(item, out var list)) makes[item] = list = [];
                list.Add(to);
            }
        }
        static List<string> Named(GameRecord record, string field) => [.. record.GetReferences(field).Select(r => r.TargetStringId)];

        foreach (var item in db.OfType(FcsRecordType.Item)) Recipe(Named(item, "ingredients"), item.StringId);
        // A station's own ingredients count for what it always makes, and for the crafts that list none
        foreach (var station in db.OfType(FcsRecordType.BuildingFunctionality))
        {
            var used = Named(station, "consumes");
            foreach (string made in Named(station, "produces")) Recipe(used, made);
            foreach (string made in Named(station, "item crafts"))
                if (station.GetBool("overrides ingredients") || db.Find(made)?.GetReferences("ingredients") is not { Count: > 0 }) Recipe(used, made);
        }

        var edible = db.OfType(FcsRecordType.Item).Where(r => ItemInfo.From(r).IsFood).Select(r => r.StringId).ToHashSet(StringComparer.Ordinal);
        bool grew = true;
        while (grew)
        {
            grew = false;
            foreach (var (item, made) in makes)
                if (!edible.Contains(item) && made.Exists(edible.Contains)) grew = edible.Add(item);
        }
        return edible;
    }
}
