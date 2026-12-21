#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>
    /// The slot fills the device has not seen end, kept in the store per player (shared by every client using it): written
    /// before a fill's first send, removed on its terminal answer, dropped when too old.
    /// </summary>
    internal sealed class EconomyFillStore
    {
        /// <summary>A pending fill older than this is dropped, not sent again: the inventory is read for the server's truth.</summary>
        internal const long PendingFillMaxAgeMs = 10 * 60_000;

        readonly IKrtuStore store;
        readonly Resolved options;
        readonly EconomyCopy copy;
        readonly Func<string, Task> announce;

        /// <param name="announce">Tells the listeners the kept copy again, with the slots whose fill is pending as they are now.</param>
        internal EconomyFillStore(IKrtuStore store, Resolved options, EconomyCopy copy, Func<string, Task> announce)
        {
            this.store = store;
            this.options = options;
            this.copy = copy;
            this.announce = announce;
        }

        string FillsKey(string owner) => $"{copy.Key(owner)}:fills";

        internal async Task<List<JObject>> StoredAsync(string owner)
        {
            var text = await store.GetAsync(FillsKey(owner));
            try { return text == null ? new List<JObject>() : JArray.Parse(text).OfType<JObject>().ToList(); }
            catch (JsonException) { return new List<JObject>(); }
        }

        /// <summary>A record is sendable while it is younger than the age limit; one made in the future (the device clock was set back) is expired.</summary>
        internal bool Young(JObject fill)
        {
            if (fill["createdAt"]?.Type != JTokenType.Integer) return false;
            var age = options.WallClockMs() - (long)fill["createdAt"]!;
            return age >= 0 && age < options.PendingFillMaxAgeMs;
        }

        /// <summary>The pending fills that may still be sent again (younger than the age limit).</summary>
        internal async Task<List<JObject>> PendingAsync(string owner) => (await StoredAsync(owner)).Where(Young).ToList();

        /// <summary>The slots (<see cref="EconomyParse.SlotKey"/>) whose fill has no known end and may still be sent again (younger than the age limit).</summary>
        internal async Task<HashSet<string>> PendingSlotsAsync(string owner, string? ended = null) =>
            (await PendingAsync(owner)).Where(p => EconomyParse.Text(p["requestId"]) != ended).Select(p => EconomyParse.SlotKey(EconomyParse.GroupOf(p), (int)p["index"]!)).ToHashSet();

        async Task WriteAsync(string owner, IEnumerable<JObject> rest)
        {
            var array = new JArray(rest);
            if (array.Count == 0) await store.DeleteAsync(FillsKey(owner));
            else await store.SetAsync(FillsKey(owner), array.ToString(Formatting.None));
        }

        /// <summary>Removes the fill <paramref name="requestId"/>; <paramref name="tellIt"/>: the copy is told again without the slot's pending mark.</summary>
        internal async Task DropAsync(string owner, string requestId, bool tellIt)
        {
            using (await copy.LockAsync(owner))
                await WriteAsync(owner, (await StoredAsync(owner)).Where(p => EconomyParse.Text(p["requestId"]) != requestId));
            if (tellIt) await announce(owner);
        }

        /// <summary>
        /// Removes the pending fills older than the age limit: the server's truth is read instead. The copy is marked to be read again,
        /// so a fill never builds on a view from before a commit the dropped fill may have made.
        /// </summary>
        internal async Task DropExpiredAsync(string owner)
        {
            bool dropped;
            using (await copy.LockAsync(owner))
            {
                var all = await StoredAsync(owner);
                var live = all.Where(Young).ToList();
                dropped = live.Count != all.Count;
                if (dropped)
                {
                    await WriteAsync(owner, live);
                    if (await copy.KeptAsync(owner) != null) await copy.SetResyncAsync(owner);
                }
            }
            if (dropped) await announce(owner);
        }

        /// <summary>
        /// One step under the store lock: the slot's live pending record (of this instance or of any sharing the store), or else, with
        /// the inventory copy read, the new fill chosen from it and written as the slot's only record. The choice and the claim are one
        /// step, so two instances never choose for the same slot from the same snapshot. <c>Read</c>: the copy must be read first (none
        /// kept, or one marked to be read again and not yet tried); <c>HadCopy</c>: a failed read may then use the copy.
        /// </summary>
        internal async Task<(JObject? Pending, JObject? Fill, bool Read, bool HadCopy)> ClaimAsync(string owner, string group, int index, string itemKey, bool readTried)
        {
            using (await copy.LockAsync(owner))
            {
                var all = await StoredAsync(owner);
                var pending = all.FirstOrDefault(p => EconomyParse.GroupOf(p) == group && (int)p["index"]! == index && Young(p));
                if (pending != null) return (pending, null, false, true);
                var kept = await copy.KeptAsync(owner);
                if (kept == null) return (null, null, true, false);
                if (!readTried && await copy.NeedsResyncAsync(owner)) return (null, null, true, true);
                var slot = EconomyParse.RawSlots(kept, group).FirstOrDefault(s => (int?)s["index"] == index)
                    ?? throw new ArgumentException($"The inventory has no slot {index} in the group {group}.", nameof(index));
                var fill = new JObject { ["index"] = index, ["itemKey"] = itemKey, ["emptyVersion"] = EconomyParse.Text(slot["emptyVersion"]), ["requestId"] = Ids.UuidV7(), ["createdAt"] = options.WallClockMs() };
                if (group != Economy.DefaultSlotGroup) fill["group"] = group;
                await WriteAsync(owner, all.Where(p => EconomyParse.GroupOf(p) != group || (int)p["index"]! != index).Append(fill));
                return (null, fill, false, true);
            }
        }
    }
}
