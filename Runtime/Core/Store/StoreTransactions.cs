#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Krtuworks.Internal
{
    /// <summary>
    /// The store's side of a purchase: the transactions it lists unfinished, and finishing one. A transaction is finished ONLY with the server's grant
    /// receipt (or its say-so that the outcome is recorded for good); a failure in the store keeps it unfinished and the next launch sends it again.
    /// Also tells the game once per purchase and launch that a purchase was sold twice.
    /// </summary>
    internal sealed class StoreTransactions
    {
        readonly IMobileStoreBridge bridge;
        readonly Func<string?> subject;
        readonly Action<Purchase> duplicateTold;
        readonly HashSet<string> told = new HashSet<string>();

        internal StoreTransactions(IMobileStoreBridge bridge, Func<string?> subject, Action<Purchase> duplicateTold)
        {
            this.bridge = bridge;
            this.subject = subject;
            this.duplicateTold = duplicateTold;
        }

        internal bool AppFinishes => bridge.AppFinishes;

        internal static string KeyOf(StoreProof proof) => $"{proof.Store}:{proof.TransactionId}";

        /// <summary>Finishes the store transaction when the server's answer carries its receipt, or says its outcome is recorded for good (`finish`) and the store has the app finish its transactions; never otherwise. True when it was finished.</summary>
        internal async Task<bool> FinishWithAsync(StoreProof proof, StoreAnswer answer)
        {
            // Without a receipt or the server's say-so the store keeps the transaction unfinished and it is sent again.
            if (answer.GrantId == null && !(answer.Finish && bridge.AppFinishes)) return false;
            return await FinishInStoreAsync(proof, answer.GrantId ?? "");
        }

        internal async Task<bool> FinishInStoreAsync(StoreProof proof, string grantId)
        {
            try
            {
                await bridge.FinishAsync(proof, new ServerGrantReceipt(grantId));
                return true;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception)
            {
                // the store keeps the transaction unfinished; the next launch sends it again and finishes it with the same receipt
                return false;
            }
        }

        internal async Task<IReadOnlyList<StoreProof>> UnfinishedAsync()
        {
            try { return await bridge.ListUnfinishedAsync(); }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { return new List<StoreProof>(); }
        }

        /// <summary>Tells the game once per purchase and launch that a purchase was sold twice and the player can ask the store for the money back.</summary>
        internal void TellDuplicate(string owner, Purchase purchase)
        {
            if (purchase.Duplicate?.Action != "REQUEST_REFUND" || subject() != owner) return;
            lock (told) if (!told.Add($"{owner}:{purchase.Id}")) return;
            duplicateTold(purchase);
        }
    }
}
