#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Internal
{
    /// <summary>Restoring purchases: the transactions the store knows are sent in pieces of 20 at the server's pace and each result is told; and the refund request for a purchase sold twice.</summary>
    internal sealed class StoreRestore
    {
        internal const int Piece = 20;
        /// <summary>The most a restore waits in all for the server's pace (it answers 100 proofs a minute).</summary>
        internal const long MaxWaitMs = 10 * 60_000;
        const double DefaultWaitSeconds = 60;

        readonly Resolved options;
        readonly IMobileStoreBridge bridge;
        readonly StoreOrders orders;
        readonly StoreTransactions transactions;
        readonly Func<Task> granted;
        readonly CancellationToken stop;
        /// <summary>What the server called final in this run, by player and transaction: a restore that goes on after the server's pace does not ask again.</summary>
        readonly Dictionary<string, StoreRestoreEntry> answered = new Dictionary<string, StoreRestoreEntry>();

        internal StoreRestore(Resolved options, IMobileStoreBridge bridge, StoreOrders orders, StoreTransactions transactions, Func<Task> granted, CancellationToken stop)
        {
            this.options = options;
            this.stop = stop;
            this.bridge = bridge;
            this.orders = orders;
            this.transactions = transactions;
            this.granted = granted;
        }

        /// <summary>Sends the transactions the store knows (unfinished and history) in pieces of 20.</summary>
        internal async Task<IReadOnlyList<StoreRestoreEntry>> RestoreAsync()
        {
            var owner = orders.Player();
            var turn = orders.Turn();
            var stillOpen = await transactions.UnfinishedAsync();
            IReadOnlyList<StoreProof> history = new List<StoreProof>();
            try { history = await bridge.ListHistoryAsync(); }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { /* the store's history is read again by the next restore */ }
            var all = new List<StoreProof>();
            var seen = new HashSet<string>();
            var openKeys = new HashSet<string>();
            foreach (var proof in stillOpen)
            {
                openKeys.Add(StoreTransactions.KeyOf(proof));
                if (seen.Add(StoreTransactions.KeyOf(proof))) all.Add(proof);
            }
            foreach (var proof in history)
                if (seen.Add(StoreTransactions.KeyOf(proof))) all.Add(proof);
            return await RestoreProofsAsync(owner, turn, all, openKeys);
        }

        /// <summary>
        /// The proofs in pieces to the server; for each granted row of an unfinished transaction the proof is sent to the order the row names and finished
        /// with its receipt. The server counts one read per proof, a minute at a time: a piece it asks to wait for (`429` with its `retryAfter`) waits
        /// that long and is sent again, up to <see cref="MaxWaitMs"/> in all; a transaction the server called final is not asked again in this run.
        /// </summary>
        internal async Task<List<StoreRestoreEntry>> RestoreProofsAsync(string owner, int turn, IReadOnlyList<StoreProof> proofs, ISet<string> unfinishedKeys)
        {
            var entries = new List<StoreRestoreEntry>();
            var todo = new List<int>();
            for (var at = 0; at < proofs.Count; at++)
            {
                StoreRestoreEntry? done;
                lock (answered) answered.TryGetValue(AnswerKey(owner, proofs[at]), out done);
                if (done != null) entries.Add(new StoreRestoreEntry { Index = at, Outcome = done.Outcome, PurchaseId = done.PurchaseId, Reason = done.Reason });
                else todo.Add(at);
            }
            var waited = 0L;
            for (var start = 0; start < todo.Count; start += Piece)
            {
                var piece = todo.Skip(start).Take(Piece).ToList();
                var sent = new JArray(piece.Select(at => proofs[at].Wire));
                Answer answer;
                while (true)
                {
                    var session = await orders.SessionAsync("A restore");
                    try
                    {
                        answer = await orders.CallAsync(owner, turn, "/v1/me/economy/store/restore", "POST", new JObject { ["sessionId"] = session, ["proofs"] = sent });
                        break;
                    }
                    catch (KrtuworksException err) when (err.Status == 429)
                    {
                        var wait = (long)Math.Ceiling((err.RetryAfter ?? DefaultWaitSeconds) * 1000);
                        if (waited + wait > MaxWaitMs) throw;
                        waited += wait;
                        await options.Delay(TimeSpan.FromMilliseconds(wait), stop);
                    }
                }
                foreach (var item in (answer.Json?["results"] as JArray ?? new JArray()).OfType<JObject>())
                {
                    if (item["index"]?.Type != JTokenType.Integer) continue;
                    var at = (int)item["index"]!;
                    if (at < 0 || at >= piece.Count) continue;
                    var entry = new StoreRestoreEntry
                    {
                        Index = piece[at],
                        Outcome = StoreAnswer.TextOrNull(item["result"]) ?? "",
                        PurchaseId = StoreAnswer.TextOrNull(item["purchaseId"]),
                        Reason = StoreAnswer.TextOrNull(item["reason"]),
                    };
                    var settled = await FinishRowAsync(owner, turn, entry, item, proofs[piece[at]], unfinishedKeys);
                    if (settled && StoreAnswer.FinishFlag(item))
                    {
                        lock (answered) answered[AnswerKey(owner, proofs[piece[at]])] = entry;
                    }
                    entries.Add(entry);
                }
            }
            entries.Sort((a, b) => a.Index.CompareTo(b.Index));
            return entries;
        }

        static string AnswerKey(string owner, StoreProof proof) => $"{owner}|{StoreTransactions.KeyOf(proof)}";

        /// <summary>Sends and finishes what the row asks for; false when that did not work and the next launch has to do it again.</summary>
        async Task<bool> FinishRowAsync(string owner, int turn, StoreRestoreEntry entry, JObject item, StoreProof proof, ISet<string> unfinishedKeys)
        {
            var open = unfinishedKeys.Contains(StoreTransactions.KeyOf(proof));
            if ((entry.Outcome == "GRANTED" || entry.Outcome == "ALREADY") && entry.PurchaseId != null && open)
            {
                // The restore's answer names the purchase; the receipt that finishes the transaction comes from its proof answer.
                try
                {
                    var settled = await orders.SendProofAsync(owner, turn, entry.PurchaseId, proof);
                    await transactions.FinishWithAsync(proof, settled);
                    transactions.TellDuplicate(owner, settled.Purchase);
                    if (settled.Purchase.Status == PurchaseStatuses.Completed) await granted();
                }
                catch (KrtuworksException err) when (err.Code != "context_changed") { return false; /* the next launch sends it again */ }
            }
            else if (StoreAnswer.FinishFlag(item) && transactions.AppFinishes && open)
                return await transactions.FinishInStoreAsync(proof, "");
            return true;
        }

        /// <summary>The player asked to get the money back for a purchase sold twice: opens the store's refund request and tells the server.</summary>
        internal async Task<Purchase> BeginRefundRequestAsync(string purchaseId)
        {
            var owner = orders.Player();
            var turn = orders.Turn();
            var current = await orders.FetchAsync(owner, turn, purchaseId);
            if (current.Duplicate?.Action != "REQUEST_REFUND" || current.Duplicate.TransactionId == null)
                throw new KrtuworksException("refund_request_not_open", "This purchase has no refund request to open.", 409);
            StoreRefundStatus status;
            try { status = await bridge.BeginRefundRequestAsync(current.Duplicate.TransactionId); }
            catch (OperationCanceledException) { throw; }
            catch (Exception inner) { throw new KrtuworksException("refund_unavailable", "The store could not open the refund request.", inner: inner); }
            // A sheet the player closed (or that never answered) asked the store for nothing: the card stays as it was and the player can try again.
            if (status != StoreRefundStatus.Success) return current;
            var session = await orders.SessionAsync("A refund request");
            var answer = await orders.DuplicateRequestedAsync(owner, turn, purchaseId, session);
            return answer.Json?["purchase"] is JObject after ? EconomyParse.PurchaseFrom(after) : current;
        }
    }
}
