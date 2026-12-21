#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Krtuworks.Internal
{
    /// <summary>The reports waiting on the device, kept per player in the store; one report is one record.</summary>
    internal sealed class CrashQueue
    {
        readonly Resolved opts;
        readonly IKrtuStore store;

        internal CrashQueue(Resolved opts, IKrtuStore store)
        {
            this.opts = opts;
            this.store = store;
        }

        string Prefix(string who) => $"krtu:{opts.ClientId}:crashes:{who}:";

        internal Task<IReadOnlyList<string>> KeysAsync(string who) => store.KeysAsync(Prefix(who));

        internal async Task<int> CountAsync(string who) => (await KeysAsync(who)).Count;

        internal Task PutAsync(string who, WaitingCrash report) => Json.Put(store, Prefix(who) + report.ReportId, report);

        internal Task PutAtAsync(string key, WaitingCrash report) => Json.Put(store, key, report);

        internal Task DeleteAsync(string key) => store.DeleteAsync(key);

        /// <summary>The reports of <paramref name="who"/> with the key each is kept under; a record that cannot be read is no report.</summary>
        internal async Task<List<(string Key, WaitingCrash W)>> ListAsync(string who)
        {
            var queue = new List<(string Key, WaitingCrash W)>();
            foreach (var key in await KeysAsync(who))
            {
                var w = await Json.Get<WaitingCrash>(store, key);
                if (w != null) queue.Add((key, w));
            }
            return queue;
        }

        /// <summary>Hands one owner's waiting reports to another (the anonymous queue to the first player, a confirmed merge).</summary>
        internal async Task MoveAsync(string from, string to)
        {
            foreach (var key in await KeysAsync(from))
            {
                var w = await Json.Get<WaitingCrash>(store, key);
                if (w != null) await PutAsync(to, w);
                await store.DeleteAsync(key);
            }
        }

        /// <summary>Removes every report of <paramref name="who"/>; the crash folders their dumps wait in are handed to <paramref name="release"/> first.</summary>
        internal async Task DropAsync(string who, System.Func<string, Task> release)
        {
            await Erasing.EachAsync(KeysAsync(who), async key =>
            {
                var w = await Json.Get<WaitingCrash>(store, key);
                if (w?.DumpId != null) await release(w.DumpId);
                await store.DeleteAsync(key);
            });
        }

        /// <summary>The crash folders the waiting reports of every player still need.</summary>
        internal async Task<HashSet<string>> DumpIdsAsync()
        {
            var ids = new HashSet<string>();
            foreach (var key in await store.KeysAsync($"krtu:{opts.ClientId}:crashes:"))
            {
                var w = await Json.Get<WaitingCrash>(store, key);
                if (w?.DumpId != null) ids.Add(w.DumpId);
            }
            return ids;
        }
    }
}
