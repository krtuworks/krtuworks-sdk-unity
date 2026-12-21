#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>The device's records of unfinished real-money purchases: written before the purchase is opened, removed when it ends.</summary>
    internal sealed class EconomyRecords : PlayerData
    {
        /// <summary>The device keeps this many unfinished purchase records per player.</summary>
        internal const int RecordsKept = 4;

        readonly Resolved options;
        readonly IKrtuStore store;

        internal EconomyRecords(Resolved options, IKrtuStore store)
        {
            this.options = options;
            this.store = store;
        }

        /// <summary>One change of the player's records at a time, in this process and in every process that shares the store: each one reads the record and writes it back.</summary>
        Task<IDisposable> HoldAsync(string owner) => Locks.Take($"{Key(owner)}:lock", store);

        string Key(string owner) => $"krtu:{options.ClientId}:economy:pending:{owner}";

        /// <summary>The account is gone: its unfinished purchase records go.</summary>
        internal override async Task DeleteAsync(string owner)
        {
            using (await HoldAsync(owner)) await store.DeleteAsync(Key(owner));
        }

        internal async Task<JObject> AllAsync(string owner)
        {
            var text = await store.GetAsync(Key(owner));
            if (text == null) return new JObject();
            try { return JObject.Parse(text); }
            catch (JsonException) { return new JObject(); }
        }

        /// <summary>Writes (or, with null, removes) only this request's record; a new one beyond <see cref="RecordsKept"/> pushes the oldest out.</summary>
        internal async Task WriteAsync(string owner, string requestId, JObject? record)
        {
            using (await HoldAsync(owner))
            {
                var all = await AllAsync(owner);
                if (record == null) all.Remove(requestId);
                else
                {
                    all[requestId] = record;
                    while (all.Count > RecordsKept)
                        all.Remove(all.Properties().OrderBy(p => (long?)p.Value["startedAt"] ?? 0).First().Name);
                }
                if (all.Count == 0) await store.DeleteAsync(Key(owner));
                else await store.SetAsync(Key(owner), all.ToString(Formatting.None));
            }
        }

        /// <summary>Changes this request's record when it is still there.</summary>
        internal async Task UpdateAsync(string owner, string requestId, Action<JObject> change)
        {
            using (await HoldAsync(owner))
            {
                var all = await AllAsync(owner);
                if (!(all[requestId] is JObject record)) return;
                change(record);
                await store.SetAsync(Key(owner), all.ToString(Formatting.None));
            }
        }
    }
}
