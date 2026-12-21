#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Krtuworks.Internal
{
    /// <summary>
    /// The real-money purchase on a phone (App Store, Google Play): the server opens the purchase and gives the per-order account
    /// token, the phone's store takes the payment, the transaction goes to the server, and ONLY the server's grant receipt lets the
    /// bridge finish the store transaction. A transaction that never got its receipt stays unfinished in the store and is sent again
    /// at every launch (the server answers the same receipt), so a paid purchase is never lost and never finished without a grant.
    /// The parts in <c>Store/</c> each own their state; this class gates the calls and wires them.
    /// </summary>
    internal sealed class MobileStore
    {
        internal const string SubscriptionType = "SUBSCRIPTION";

        readonly Resolved options;
        readonly Func<string, bool> moduleOn;
        readonly IMobileStoreBridge? bridge;
        readonly StoreCheckout checkout;
        readonly StoreSettling settling;
        readonly StoreRestore restore;
        readonly StoreRecovery recovery;
        /// <summary>The purchases this device started, per player.</summary>
        internal readonly PlayerData Records;

        internal MobileStore(Resolved options, Api api, IKrtuStore store, Func<string?> subject, Func<int> generation, Func<bool, Task<string?>> sessionId,
            Func<string, bool> moduleOn, IMobileStoreBridge? bridge, Func<Task> granted, Action<Purchase> duplicateTold, CancellationToken stop)
        {
            this.options = options;
            this.moduleOn = moduleOn;
            this.bridge = bridge;
            var orders = new StoreOrders(options, api, subject, generation, sessionId, stop);
            var records = new StoreRecords(options, store);
            Records = records;
            // The parts that touch the store are reached only after Gate() (or Active) has found the bridge.
            var phone = bridge!;
            var transactions = new StoreTransactions(phone, subject, duplicateTold);
            settling = new StoreSettling(orders, transactions, records, granted);
            checkout = new StoreCheckout(options, orders, records, transactions, settling, granted, stop);
            restore = new StoreRestore(options, phone, orders, transactions, granted, stop);
            recovery = new StoreRecovery(options, api, orders, records, transactions, settling, restore);
        }

        /// <summary>The store's view of a catalog product: a subscription is queried and bought as one, with the store's own extras of the product the server gave.</summary>
        internal static StoreSku SkuOf(CatalogProduct product) => new StoreSku
        {
            Id = product.StoreProductId ?? "",
            Subscription = product.Type == SubscriptionType,
            Extras = product.StoreExtras,
        };

        /// <summary>A game with a store bridge: the store sells, whatever the platform's name.</summary>
        internal bool Active => options.Game && bridge != null;

        /// <summary>Throws `platform_not_supported` unless <see cref="Active"/>.</summary>
        internal IMobileStoreBridge Gate() =>
            Active ? bridge! : throw new KrtuworksException("platform_not_supported", "Store purchases need the platform's store and its bridge.", 422);

        IMobileStoreBridge FlowGate()
        {
            var open = Gate();
            if (!moduleOn("purchases") || !moduleOn("sessions")) throw new KrtuworksException("module_disabled", "Purchases are off in this app.", 403);
            return open;
        }

        internal async Task<PurchaseResult> PurchaseAsync(string productKey, string offerId, string? language) =>
            await checkout.PurchaseAsync(FlowGate(), productKey, offerId, language);

        internal async Task<Purchase> SubmitProofAsync(string purchaseId, StoreProof proof)
        {
            Gate();
            return await settling.SubmitProofAsync(purchaseId, proof);
        }

        internal async Task<Purchase> SyncAsync(string purchaseId)
        {
            Gate();
            return await settling.SyncAsync(purchaseId);
        }

        internal async Task<IReadOnlyList<StoreRestoreEntry>> RestoreAsync()
        {
            Gate();
            return await restore.RestoreAsync();
        }

        internal async Task<Purchase> BeginRefundRequestAsync(string purchaseId)
        {
            Gate();
            return await restore.BeginRefundRequestAsync(purchaseId);
        }

        internal Task<IReadOnlyList<StoreProduct>> ProductsAsync(IReadOnlyList<StoreSku> skus) => Gate().ListProductsAsync(skus);

        internal Task<string> StorefrontAsync() => Gate().StorefrontAsync();

        /// <summary>At a phone player's arrival: the transactions the store left unfinished are settled, then the purchases this device started.</summary>
        internal Task RecoverAsync() => Active ? recovery.RecoverAsync() : Task.CompletedTask;
    }
}
