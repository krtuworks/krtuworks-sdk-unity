#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Internal
{
    /// <summary>
    /// The whole purchase on a phone: opens it on the server, buys in the store, sends the transaction, finishes it with the receipt. Ends with a
    /// final status, `AWAITING_APPROVAL` (the store waits for someone's approval: the transaction comes back later), or `PENDING` (not known yet:
    /// the next launch settles it). A purchase the player cancels in the store ends `CANCELED` and sends nothing to the server.
    /// </summary>
    internal sealed class StoreCheckout
    {
        internal int PollEveryMs = 2000;
        internal int PollForMs = 60000;
        /// <summary>A purchase whose first answer never came is looked for in the server's list; a record this old that is not there is dropped.</summary>
        internal const long UnseenForMs = 120000;

        readonly Resolved options;
        readonly StoreOrders orders;
        readonly StoreRecords records;
        readonly StoreTransactions transactions;
        readonly StoreSettling settling;
        readonly Func<Task> granted;
        readonly CancellationToken stop;
        readonly HashSet<string> flowing = new HashSet<string>();

        internal StoreCheckout(Resolved options, StoreOrders orders, StoreRecords records, StoreTransactions transactions, StoreSettling settling, Func<Task> granted, CancellationToken stop)
        {
            this.options = options;
            this.orders = orders;
            this.records = records;
            this.transactions = transactions;
            this.settling = settling;
            this.granted = granted;
            this.stop = stop;
        }

        internal async Task<PurchaseResult> PurchaseAsync(IMobileStoreBridge phone, string productKey, string offerId, string? language)
        {
            var owner = orders.Player();
            var turn = orders.Turn();
            lock (flowing)
            {
                if (!flowing.Add(owner)) throw new KrtuworksException("purchase_in_progress", "A purchase of this player is still running on this device.", 409);
            }
            try
            {
                return await FlowAsync(phone, owner, turn, productKey, offerId, language);
            }
            finally
            {
                lock (flowing) flowing.Remove(owner);
            }
        }

        /// <summary>Opens the purchase on the server; null when no answer came (the request may have arrived: the record stays).</summary>
        async Task<Purchase?> OpenAsync(string owner, int turn, string requestId, string productKey, string offerId, string? language)
        {
            // One repeat of the same request after a lost answer: the server answers the same purchase.
            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    var session = await orders.SessionAsync("A purchase");
                    var body = new JObject { ["productKey"] = productKey, ["offerId"] = offerId, ["requestId"] = requestId, ["sessionId"] = session };
                    if (language != null) body["language"] = language;
                    var answer = await orders.CallAsync(owner, turn, "/v1/me/economy/purchases", "POST", body);
                    return EconomyParse.PurchaseFrom(answer.Json?["purchase"] as JObject ?? new JObject());
                }
                catch (KrtuworksException err)
                {
                    if (err.Code == "context_changed") throw;
                    if (StoreOrders.NoAnswer(err)) continue;
                    if (err.Code == "purchase_in_progress")
                    {
                        // A purchase of this product that the store never completed (the player closed the store's sheet): it goes on.
                        var id = StoreAnswer.TextOrNull(err.Details["purchaseId"]);
                        if (id != null)
                        {
                            var older = await orders.FetchAsync(owner, turn, id);
                            if (older.Product == productKey) return older;
                        }
                    }
                    throw;
                }
            }
            return null;
        }

        /// <summary>The sku the purchase opens in the store, from the order alone: the product and the store's own extras of the order. The catalog is not read again, so a catalog change between opening and checkout changes nothing.</summary>
        static StoreSku SkuFor(PurchaseStore named) => new StoreSku { Id = named.ProductId, Extras = named.Extras };

        async Task<PurchaseResult> FlowAsync(IMobileStoreBridge phone, string owner, int turn, string productKey, string offerId, string? language)
        {
            var requestId = Ids.UuidV7();
            await records.WriteAsync(owner, requestId, StoreRecords.New(productKey, offerId, options.WallClockMs()));
            Purchase? opened;
            try
            {
                opened = await OpenAsync(owner, turn, requestId, productKey, offerId, language);
            }
            catch (KrtuworksException err)
            {
                // The request may have reached the server in that case: the record stays.
                if (err.Code != "context_changed") await records.WriteAsync(owner, requestId, null);
                throw;
            }
            if (opened == null) return new PurchaseResult { Outcome = PurchaseStatuses.Pending };
            var purchase = opened;
            if (purchase.RequestId.Length > 0 && purchase.RequestId != requestId)
            {
                // The purchase that goes on was opened by an earlier request: it is the one the record names.
                await records.WriteAsync(owner, requestId, null);
                requestId = purchase.RequestId;
                await records.WriteAsync(owner, requestId, StoreRecords.New(productKey, offerId, options.WallClockMs()));
            }
            var named = purchase;
            await records.UpdateAsync(owner, requestId, r =>
            {
                r["purchaseId"] = named.Id;
                r["storeProductId"] = named.Store?.ProductId;
            });
            if (PurchaseStatuses.Final.Contains(purchase.Status)) return await EndAsync(owner, requestId, purchase, true);
            if (purchase.Status != PurchaseStatuses.AwaitingStore) return await FollowAsync(owner, turn, requestId, purchase, null, true);
            if (purchase.Store == null) throw new KrtuworksException("purchase_invalid", "The server named no store product for this purchase.", 502);
            return await BuyAsync(phone, owner, turn, requestId, purchase);
        }

        /// <summary>The store's sheet and what follows it: the proof to the server and the finish in the store.</summary>
        async Task<PurchaseResult> BuyAsync(IMobileStoreBridge phone, string owner, int turn, string requestId, Purchase purchase)
        {
            orders.StillOwner(owner, turn);
            StorePurchase bought;
            try
            {
                bought = await phone.PurchaseAsync(SkuFor(purchase.Store!), purchase.Store!.AccountToken);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception err)
            {
                bought = new StorePurchase { Kind = StorePurchaseKind.Failed, Reason = err.Message };
            }
            // A player who changed meanwhile ends it here: a paid transaction stays unfinished in the store and the next launch sends it.
            orders.StillOwner(owner, turn);
            switch (bought.Kind)
            {
                case StorePurchaseKind.Cancelled:
                    // Nothing was paid and nothing is sent: the opened purchase goes stale on the server.
                    await records.WriteAsync(owner, requestId, null);
                    return new PurchaseResult { Outcome = PurchaseStatuses.Canceled, Purchase = purchase };
                case StorePurchaseKind.Failed:
                    await records.WriteAsync(owner, requestId, null);
                    if (!string.IsNullOrEmpty(bought.Code)) throw new KrtuworksException(bought.Code!, bought.Reason, 409);
                    return new PurchaseResult { Outcome = PurchaseStatuses.Failed, Purchase = purchase };
                case StorePurchaseKind.Pending:
                    return new PurchaseResult { Outcome = PurchaseStatuses.AwaitingApproval, Purchase = purchase };
            }
            // A paid transaction without its proof cannot be sent: the store lists it unfinished and the next launch settles it.
            if (bought.Proof == null) return new PurchaseResult { Outcome = PurchaseStatuses.Pending, Purchase = purchase };
            StoreAnswer answer;
            try
            {
                answer = await orders.SendProofAsync(owner, turn, purchase.Id, bought.Proof);
            }
            catch (KrtuworksException err) when (StoreOrders.Unsettled(err))
            {
                // The store has charged: whatever did not settle the purchase leaves the transaction unfinished and the next launch settles it.
                return new PurchaseResult { Outcome = PurchaseStatuses.Pending, Purchase = purchase };
            }
            var finished = await transactions.FinishWithAsync(bought.Proof, answer);
            transactions.TellDuplicate(owner, answer.Purchase);
            if (PurchaseStatuses.InProgress(answer.Purchase.Status)) return await FollowAsync(owner, turn, requestId, answer.Purchase, bought.Proof, finished);
            return await EndAsync(owner, requestId, answer.Purchase, finished);
        }

        /// <summary>A purchase still processing is asked again every <see cref="PollEveryMs"/> until it is final or <see cref="PollForMs"/> has passed.</summary>
        async Task<PurchaseResult> FollowAsync(string owner, int turn, string requestId, Purchase purchase, StoreProof? proof, bool finished)
        {
            var until = options.WallClockMs() + PollForMs;
            while (PurchaseStatuses.InProgress(purchase.Status) && options.WallClockMs() < until)
            {
                await options.Delay(TimeSpan.FromMilliseconds(PollEveryMs), stop);
                orders.StillOwner(owner, turn);
                try
                {
                    var settled = await orders.SyncOnceAsync(owner, turn, purchase.Id);
                    purchase = settled.Purchase;
                    if (proof != null) finished = await transactions.FinishWithAsync(proof, settled) || finished;
                    else if (purchase.Status == PurchaseStatuses.Completed) finished = await settling.FromStoreAsync(owner, turn, purchase);
                    transactions.TellDuplicate(owner, purchase);
                }
                catch (KrtuworksException err) when (StoreOrders.Unsettled(err)) { /* asked again on the next round */ }
            }
            if (PurchaseStatuses.Final.Contains(purchase.Status)) return await EndAsync(owner, requestId, purchase, finished);
            return new PurchaseResult { Outcome = purchase.Status == PurchaseStatuses.AwaitingApproval ? PurchaseStatuses.AwaitingApproval : PurchaseStatuses.Pending, Purchase = purchase };
        }

        /// <summary>The purchase is over; its record goes once its store transaction is finished (a transaction without its receipt keeps it, so the next launch sends it again).</summary>
        async Task<PurchaseResult> EndAsync(string owner, string requestId, Purchase purchase, bool finished)
        {
            if (finished) await records.WriteAsync(owner, requestId, null);
            if (purchase.Status == PurchaseStatuses.Completed && orders.PlayerOrNull() == owner) await granted();
            return new PurchaseResult { Outcome = purchase.Status, Purchase = purchase };
        }
    }
}
