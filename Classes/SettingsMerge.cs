using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Diyokee;

// The settings dialog edits a copy, and the originals go on changing under it: loop sizes, effect
// knobs, the zoom, the folder being browsed. Swapping the copy in would put all of that back to what it
// was when the dialog was opened, so what is saved is the live settings plus what was edited - found by
// comparing the copy with how it started, rather than from a list of what can change that a new
// setting would have to be added to.
public static class SettingsMerge {
    public static Settings Merge(string opened, Settings edited, Settings live) =>
        Merge(JObject.Parse(opened), JObject.FromObject(edited), JObject.FromObject(live))!.ToObject<Settings>()!;

    // Null is a value that is not there: removed, or not added yet.
    private static JToken? Merge(JToken? opened, JToken? edited, JToken? live) {
        if(JToken.DeepEquals(opened, edited)) return live;
        if(JToken.DeepEquals(opened, live)) return edited;

        // Both have changed since. Whatever can be told apart inside them is; otherwise the edit wins.
        if(edited is JObject e && live is JObject l) return MergeObjects(opened as JObject ?? [], e, l);
        if(edited is JArray ea && live is JArray la && opened is JArray oa) {
            if(HaveIds(oa) && HaveIds(ea) && HaveIds(la)) return MergeById(oa, ea, la);
            if(oa.Count == ea.Count && oa.Count == la.Count && ea.Count > 0 && ea.All(x => x is JObject)) {
                return new JArray(ea.Select((x, i) => Merge(oa[i], x, la[i])));
            }
        }
        return edited;
    }

    private static JObject MergeObjects(JObject opened, JObject edited, JObject live) {
        JObject merged = [];
        foreach(string name in edited.Properties().Concat(live.Properties()).Select(p => p.Name).Distinct()) {
            if(Merge(opened[name], edited[name], live[name]) is JToken value) merged[name] = value.DeepClone();
        }
        return merged;
    }

    private static string? Id(JToken item) => (item as JObject)?.Value<string>("id");
    private static bool HaveIds(JArray items) => items.All(i => !string.IsNullOrEmpty(Id(i)));

    // In the order of the dialog, where they can be added and removed, then what was added meanwhile.
    private static JArray MergeById(JArray opened, JArray edited, JArray live) {
        JToken? In(JArray items, string id) => items.FirstOrDefault(i => Id(i) == id);

        JArray merged = [];
        foreach(string id in edited.Concat(live).Select(i => Id(i)!).Distinct()) {
            if(Merge(In(opened, id), In(edited, id), In(live, id)) is JToken item) merged.Add(item.DeepClone());
        }
        return merged;
    }
}
