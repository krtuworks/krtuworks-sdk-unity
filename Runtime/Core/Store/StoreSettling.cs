#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Krtuworks.Internal
{
    /// <summary>Settling a purchase through the store's transactions: the proof sent for an order, the server's answer finishing the transaction, the player's grant read again.</summary>
    internal sealed class StoreSettling
    {
        readonly StoreOrders orders;
        readonly StoreTransactions transactions;
        readonly StoreRecords records;
        readonly Func<Task> granted;

        internal StoreSettling(StoreOrders orders, StoreTransactions transactions, StoreRecords records, Func<Task> granted)
        {
            this.orders = orders;
            this.transactions = transactions;
            this.records = records;
            this.granted = granted;
        }

        /// <summary>Sends every unfinished store transaction of the purchase's product to it and finishes the ones the server grants; true when none is left unfinished.</summary>
        internal async Task<bool> FromStoreAsync(string owner, int turn, Purchase purchase)
        {
            if (purchase.Store == null) return true;
            var settled = true;
            foreach (var proof in await transactions.UnfinishedAsync())
            {
                if (proof.ProductId != purchase.Store.ProductId) continue;
                try
                {
                    // The server checks that the transaction belongs to this purchase, so a receipt is never used for another one's.
                    var answer = await orders.SendProofAsync(owner, turn, purchase.Id, proof);
                    settled = await transactions.FinishWithAsync(proof, answer) && settled;
                    transactions.TellDuplicate(owner, answer.Purchase);
                }
                catch (KrtuworksException err)
                {
                    if (err.Code == "context_changed") throw;
                    settled = false;
                }
            }
            return settled;
        }

        /// <summary>Sends a transaction for a purchase; when the server's answer carries the receipt the store transaction is finished.</summary>
        internal async Task<Purchase> SubmitProofAsync(string purchaseId, StoreProof proof)
        {
            var owner = orders.Player();
            var turn = orders.Turn();
            var answer = await orders.SendProofAsync(owner, turn, purchaseId, proof);
            var finished = await transactions.FinishWithAsync(proof, answer);
            transactions.TellDuplicate(owner, answer.Purchase);
            if (finished) await records.ForgetAsync(owner, purchaseId);
            if (answer.Purchase.Status == PurchaseStatuses.Completed) await granted();
            return answer.Purchase;
        }

        /// <summary>Asks the server to read the store again; a purchase that completed finishes its unfinished store transaction (through the proof).</summary>
        internal async Task<Purchase> SyncAsync(string purchaseId)
        {
            var owner = orders.Player();
            var turn = orders.Turn();
            var settled = await orders.SyncOnceAsync(owner, turn, purchaseId);
            transactions.TellDuplicate(owner, settled.Purchase);
            // A purchase the store held for approval completes here: its transaction is sent again and finished with the receipt that answer carries.
            var finished = settled.Purchase.Status != PurchaseStatuses.Completed || await FromStoreAsync(owner, turn, settled.Purchase);
            if (finished && !PurchaseStatuses.InProgress(settled.Purchase.Status)) await records.ForgetAsync(owner, purchaseId);
            return settled.Purchase;
        }

        /// <summary>
        /// Sends the transaction for the order and finishes it with the answer. The order counts as handled only once the server answered it;
        /// a refusal (another order's token, a failed read) leaves the transaction unfinished for the next launch and the order for the sync.
        /// </summary>
        internal async Task<bool> SettleProofAsync(string owner, int turn, string purchaseId, StoreProof proof, ISet<string> handled)
        {
            try
            {
                var answer = await orders.SendProofAsync(owner, turn, purchaseId, proof);
                handled.Add(purchaseId);
                var finished = await transactions.FinishWithAsync(proof, answer);
                transactions.TellDuplicate(owner, answer.Purchase);
                if (finished) await records.ForgetAsync(owner, purchaseId);
                if (answer.Purchase.Status == PurchaseStatuses.Completed) await granted();
                return true;
            }
            catch (KrtuworksException err)
            {
                if (err.Code == "context_changed") throw;
                return false;
            }
        }
    }
}
