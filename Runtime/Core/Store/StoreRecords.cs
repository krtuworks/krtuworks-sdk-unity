#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Internal
{
    /// <summary>The device's records of purchases that were opened and not yet finished: one per request id, kept per player, so a lost answer is found again at the next launch.</summary>
    internal sealed class StoreRecords : PlayerData
    {
        internal const int Kept = 4;

        readonly Resolved options;
        readonly IKrtuStore store;

        internal StoreRecords(Resolved options, IKrtuStore store)
        {
            this.options = options;
            this.store = store;
        }

        /// <summary>One change of the player's records at a time, in this process and in every process that shares the store: each one reads the record and writes it back.</summary>
        Task<IDisposable> HoldAsync(string owner) => Locks.Take($"{Key(owner)}:lock", store);

        string Key(string owner) => $"krtu:{options.ClientId}:store:pending:{owner}";

        /// <summary>The account is gone: its unfinished purchase records go.</summary>
        internal override async Task DeleteAsync(string owner)
        {
            using (await HoldAsync(owner)) await store.DeleteAsync(Key(owner));
        }

        internal static JObject New(string productKey, string offerId, long startedAt) =>
            new JObject { ["productKey"] = productKey, ["offerId"] = offerId, ["startedAt"] = startedAt, ["purchaseId"] = null, ["storeProductId"] = null };

        /// <summary>The player's records; a file that cannot be read is no records.</summary>
        internal async Task<JObject> AllAsync(string owner)
        {
            var text = await store.GetAsync(Key(owner));
            if (text == null) return new JObject();
            try { return JObject.Parse(text); }
            catch (JsonException) { return new JObject(); }
        }

        /// <summary>Writes (or, with null, removes) only this request's record; a new one beyond <see cref="Kept"/> pushes the oldest out.</summary>
        internal async Task WriteAsync(string owner, string requestId, JObject? record)
        {
            using (await HoldAsync(owner))
            {
                var all = await AllAsync(owner);
                if (record == null) all.Remove(requestId);
                else
                {
                    all[requestId] = record;
                    while (all.Count > Kept)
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

        /// <summary>Drops the records of the purchase.</summary>
        internal async Task ForgetAsync(string owner, string purchaseId)
        {
            List<string> requestIds;
            using (await HoldAsync(owner))
            {
                requestIds = (await AllAsync(owner)).Properties().Where(p => StoreAnswer.TextOrNull(p.Value["purchaseId"]) == purchaseId).Select(p => p.Name).ToList();
            }
            foreach (var requestId in requestIds) await WriteAsync(owner, requestId, null);
        }
    }
}
