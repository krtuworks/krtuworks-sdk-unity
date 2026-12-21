#nullable enable
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>The season names of an inventory answer, kept per language: the copy's money comes from the newest answer, its names from the newest answer of the language asked.</summary>
    internal static class EconomySeasonNames
    {
        /// <summary>The seasons of an answer by track: the `seasons` map, and the single `season` as the main track when the map has none.</summary>
        static List<(string Track, JObject Season)> SeasonsOf(JObject raw)
        {
            var found = new List<(string, JObject)>();
            if (raw["seasons"] is JObject map)
                foreach (var entry in map.Properties()) if (entry.Value is JObject season) found.Add((entry.Name, season));
            if (found.All(f => f.Item1 != "main") && raw["season"] is JObject main) found.Add(("main", main));
            return found;
        }

        /// <summary>The names the answer gives its seasons, with the season each name belongs to: <c>{track: {key, name}}</c>.</summary>
        internal static JObject Of(JObject raw)
        {
            var names = new JObject();
            foreach (var (track, season) in SeasonsOf(raw))
                names[track] = new JObject { ["key"] = season["key"]?.Type == JTokenType.String ? (string?)season["key"] : "", ["name"] = season["name"]?.Type == JTokenType.String ? (string?)season["name"] : "" };
            return names;
        }

        /// <summary>
        /// A copy of the answer with its seasons named by <paramref name="names"/>: a season whose key differs from the one the names were read for
        /// (the season changed meanwhile) has no name in this language and gets none, never another language's.
        /// </summary>
        internal static JObject Apply(JObject raw, JObject names)
        {
            var next = (JObject)raw.DeepClone();
            void Rename(string track, JObject season)
            {
                var known = names[track] as JObject;
                season["name"] = known != null && (string?)known["key"] == (string?)season["key"] ? (string?)known["name"] ?? "" : "";
            }
            if (next["season"] is JObject main) Rename("main", main);
            if (next["seasons"] is JObject map)
                foreach (var entry in map.Properties().ToList()) if (entry.Value is JObject season) Rename(entry.Name, season);
            return next;
        }
    }
}
