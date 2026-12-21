#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Internal
{
    /// <summary>
    /// At a phone player's arrival: every transaction the store shows unfinished is sent (the server answers the same receipt) and finished
    /// with it, then the purchases this device started are settled.
    /// </summary>
    internal sealed class StoreRecovery
    {
        readonly Resolved options;
        readonly Api api;
        readonly StoreOrders orders;
        readonly StoreRecords records;
        readonly StoreTransactions transactions;
        readonly StoreSettling settling;
        readonly StoreRestore restore;

        internal StoreRecovery(Resolved options, Api api, StoreOrders orders, StoreRecords records, StoreTransactions transactions, StoreSettling settling, StoreRestore restore)
        {
            this.options = options;
            this.api = api;
            this.orders = orders;
            this.records = records;
            this.transactions = transactions;
            this.settling = settling;
            this.restore = restore;
        }

        internal async Task RecoverAsync()
        {
            var owner = orders.PlayerOrNull();
            if (owner == null) return;
            var turn = orders.Turn();
            try
            {
                var handled = new HashSet<string>();
                var used = new HashSet<string>();
                var kept = await records.AllAsync(owner);
                var open = (await transactions.UnfinishedAsync()).ToList();
                var waiting = await SettleNamedAsync(owner, turn, open, used, handled);
                await SettleByProductAsync(owner, turn, waiting, kept, used, handled);
                foreach (var entry in (await records.AllAsync(owner)).Properties().ToList())
                    if (entry.Value is JObject record) await RecoverRecordAsync(owner, turn, entry.Name, record, handled);
            }
            catch (KrtuworksException) { /* the next launch tries again */ }
            catch (OperationCanceledException) { /* shut down */ }
        }

        /// <summary>The server pairs each transaction with its order (by the token the order carries); a local guess by product could land a proof on the wrong order. Returns the transactions still pending that name no order.</summary>
        async Task<List<StoreProof>> SettleNamedAsync(string owner, int turn, List<StoreProof> open, ISet<string> used, ISet<string> handled)
        {
            var answers = new List<StoreRestoreEntry>();
            if (open.Count > 0)
            {
                try { answers = await restore.RestoreProofsAsync(owner, turn, open, new HashSet<string>(open.Select(StoreTransactions.KeyOf))); }
                catch (KrtuworksException err) when (err.Code != "context_changed") { /* the next launch tries again */ }
            }
            var waiting = new List<StoreProof>();
            foreach (var entry in answers)
            {
                if (entry.Outcome != "PENDING") continue;
                var proof = open[entry.Index];
                if (entry.PurchaseId == null) waiting.Add(proof);
                else if (used.Add(entry.PurchaseId)) await settling.SettleProofAsync(owner, turn, entry.PurchaseId, proof, handled);
            }
            return waiting;
        }

        /// <summary>Only a store read that is still pending names no order: the product is the last hint left.</summary>
        async Task SettleByProductAsync(string owner, int turn, List<StoreProof> waiting, JObject kept, ISet<string> used, ISet<string> handled)
        {
            foreach (var proof in waiting)
            {
                string? purchaseId = null;
                foreach (var entry in kept.Properties())
                {
                    var id = StoreAnswer.TextOrNull(entry.Value["purchaseId"]);
                    if (id != null && StoreAnswer.TextOrNull(entry.Value["storeProductId"]) == proof.ProductId && !used.Contains(id))
                    {
                        purchaseId = id;
                        break;
                    }
                }
                if (purchaseId == null) continue;
                used.Add(purchaseId);
                if (!await settling.SettleProofAsync(owner, turn, purchaseId, proof, handled)) used.Remove(purchaseId);
            }
        }

        async Task RecoverRecordAsync(string owner, int turn, string requestId, JObject value, ISet<string> handled)
        {
            var purchaseId = StoreAnswer.TextOrNull(value["purchaseId"]);
            if (purchaseId == null)
            {
                // The answer that opened the purchase never came: the server's list says whether the request arrived.
                var answer = await api.PlayerAsync("/v1/me/economy/purchases", new PlayerCall
                {
                    Owner = owner,
                    ExpectGeneration = turn,
                    Query = new Dictionary<string, string?> { ["limit"] = "20" },
                });
                foreach (var item in (answer.Json?["purchases"] as JArray ?? new JArray()).OfType<JObject>())
                    if (StoreAnswer.TextOrNull(item["requestId"]) == requestId) purchaseId = StoreAnswer.TextOrNull(item["id"]);
                if (purchaseId == null)
                {
                    var startedAt = value["startedAt"]?.Type == JTokenType.Integer ? (long?)value["startedAt"] : null;
                    var now = options.WallClockMs();
                    if (startedAt == null || now < startedAt || now - startedAt >= StoreCheckout.UnseenForMs) await records.WriteAsync(owner, requestId, null);
                    return;
                }
                var found = purchaseId;
                await records.UpdateAsync(owner, requestId, r => r["purchaseId"] = found);
            }
            if (handled.Contains(purchaseId)) return;
            var settled = await orders.SyncOnceAsync(owner, turn, purchaseId);
            transactions.TellDuplicate(owner, settled.Purchase);
            // A purchase that was opened and never paid (no unfinished transaction at this arrival) is over for this device too.
            if (!PurchaseStatuses.InProgress(settled.Purchase.Status)) await records.WriteAsync(owner, requestId, null);
        }
    }
}
