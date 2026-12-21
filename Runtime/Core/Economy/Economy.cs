#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Krtuworks.Internal;

namespace Krtuworks
{
    /// <summary>
    /// The player's economy in this app and environment (krtuworks-sdk-js/src/economy.ts has the reads and the fill): the inventory,
    /// the catalog, the purchases, the currency fill of a slot, and on Steam the real-money purchase with the overlay's approval.
    /// Each subject has its own class (inventory reads, slots, items, purchases, records, the phone's store); this one wires them.
    /// </summary>
    public sealed class Economy
    {
        /// <summary>The slot group of an app that has only the one bank every app had before slot groups.</summary>
        public const string DefaultSlotGroup = "default";

        readonly Resolved options;
        readonly EconomyCalls calls;
        readonly EconomyInventoryReads inventory;
        readonly EconomyCatalogReads catalog;
        readonly EconomySlots slots;
        readonly EconomyItems items;
        readonly EconomyPurchases purchases;
        readonly EconomyOrdered ordered;
        readonly EconomyRecovery recovery;
        readonly Func<string?> subject;
        readonly Func<int> generation;
        readonly MobileStore mobile;

        /// <summary>The launch's recovery of unfinished purchases (the tests await it).</summary>
        internal Task Recovery = Task.CompletedTask;
        /// <summary>What the economy keeps for a player: the inventory copy with its fills, the purchase records and the phone store's records.</summary>
        internal readonly IReadOnlyList<PlayerData> PlayerOwners;

        /// <summary>
        /// A purchase was sold twice (a phone's two stores) and the player can ask the store for the money back
        /// (<see cref="Purchase.Duplicate"/> action `REQUEST_REFUND`). Told once per purchase and launch, for the player it is for: the game
        /// opens its own window; it does not open the store's request itself (<see cref="BeginStoreRefundRequestAsync"/> does, on the player's action).
        /// </summary>
        public event Action<Purchase>? DuplicatePurchase;

        internal Economy(Resolved options, Api api, IKrtuStore store, Func<string?> subject, Func<int> generation, Func<bool, Task<string?>> sessionId,
            Func<string, bool> moduleOn, IPlatformPurchases? platform, IMobileStoreBridge? storeBridge, CancellationToken stop)
        {
            this.options = options;
            this.subject = subject;
            this.generation = generation;
            calls = new EconomyCalls(api, subject, generation);
            var copy = new EconomyCopy(store, options);
            var fills = new EconomyFillStore(store, options, copy, owner => inventory!.AnnounceAsync(owner));
            inventory = new EconomyInventoryReads(calls, copy, fills, (owner, fill) => slots!.Resume(owner, fill), options.Locale);
            catalog = new EconomyCatalogReads(options, calls, sessionId);
            slots = new EconomySlots(options, calls, copy, fills, inventory, stop);
            items = new EconomyItems(options, calls, copy, inventory, stop);
            var records = new EconomyRecords(options, store);
            purchases = new EconomyPurchases(options, calls, records, inventory, platform, sessionId, moduleOn, stop);
            ordered = new EconomyOrdered(calls);
            recovery = new EconomyRecovery(options, calls, records, purchases, stop);
            mobile = new MobileStore(options, api, store, subject, generation, sessionId, moduleOn, storeBridge, inventory.RefreshQuietlyAsync, purchase => Listeners.Tell(DuplicatePurchase, purchase), stop);
            PlayerOwners = new PlayerData[] { copy, records, mobile.Records };
        }

        /// <summary>Called with the inventory each time a server answer replaced the copy kept on this device.</summary>
        public event Action<EconomyInventory>? Changed
        {
            add => inventory.Changed += value;
            remove => inventory.Changed -= value;
        }

        /// <summary>A processing purchase is asked again for this long (the tests shorten it).</summary>
        internal int PollForMs
        {
            get => purchases.PollForMs;
            set => purchases.PollForMs = value;
        }

        // ── Inventory, catalog, purchases ─────────────────────────────────────

        /// <summary>
        /// `GET /v1/me/economy`: the server's inventory, kept on this device for offline showing.
        /// An answer whose request started before the copy's newest answer (a read or a fill) replaces nothing: the newer copy
        /// comes back instead. So does an answer to a read during which a fill succeeded: it may predate the fill, and the copy is
        /// marked to be read again.
        /// </summary>
        public Task<EconomyInventory> GetInventoryAsync() => inventory.GetAsync();

        /// <summary>The copy of the inventory kept on this device (<see cref="EconomyInventory.Stale"/>), or null when there is none for this player.</summary>
        public Task<EconomyInventory?> GetKeptInventoryAsync() => inventory.GetKeptAsync();

        /// <summary>
        /// `GET /v1/me/economy/catalog`: every product with its contents and, for a linked Steam session, the offer for the
        /// player's wallet (the open session is named; without one every product says why it has no offer).
        /// </summary>
        public Task<EconomyCatalog> GetCatalogAsync() => catalog.GetAsync();

        /// <summary>One purchase of the player (the server does not ask Steam for it).</summary>
        public Task<Purchase> GetPurchaseAsync(string id) => purchases.GetAsync(id);

        /// <summary>The player's purchases, newest first (<paramref name="limit"/> 1-50).</summary>
        public async Task<IReadOnlyList<Purchase>> GetPurchasesAsync(int limit = 20) => await purchases.ListAsync(calls.Player(), null, limit, null);

        // ── Ordered orders (products prepared by hand after payment) ──────────

        /// <summary>`GET /v1/me/economy/ordered`: the player's ordered orders of this app and environment, newest first (at most 50).</summary>
        public Task<IReadOnlyList<OrderedOrder>> GetOrderedOrdersAsync() => ordered.ListAsync();

        /// <summary>
        /// `POST …/ordered/{id}/choice`: <see cref="OrderedChoices.Wait"/> (changeable) or <see cref="OrderedChoices.Refund"/> (final) once the extra
        /// days passed. A choice the order does not offer now is refused `choice_not_offered`; <c>Details["choices"]</c> names what is open.
        /// </summary>
        public Task<OrderedChange> ChooseOrderedAsync(string id, string choice) => ordered.ChooseAsync(id, choice);

        /// <summary>`POST …/ordered/{id}/refund-consent`: allows or withdraws the store being told the order was not delivered; a store that does not ask is refused `consent_not_asked`.</summary>
        public Task<OrderedChange> SetOrderedRefundConsentAsync(string id, bool consent) => ordered.SetRefundConsentAsync(id, consent);

        /// <summary>
        /// `POST …/ordered/{id}/refund-page`: reports what happened on the store's own refund sheet, which the game opens itself
        /// (<see cref="RefundPageEvents"/>). A store the server refunds itself is refused `refund_page_not_used`; a cancel with no open sheet `refund_page_not_open`.
        /// </summary>
        public Task<OrderedOrder> ReportOrderedRefundPageAsync(string id, string eventName) => ordered.ReportRefundPageAsync(id, eventName);

        // ── Slots and items ───────────────────────────────────────────────────

        /// <summary>
        /// Buys a slot item with currency into the empty slot <paramref name="index"/> (the number the player sees) of the slot group
        /// <paramref name="group"/> (default <c>default</c>; a slot is its group and its number, so slot 1 of two groups are two slots with their own
        /// pending fills), for the slot version the last inventory read showed (it is read first when this player has none kept). A slot version is filled
        /// once: a repeat of a fill whose answer was lost is answered <see cref="SlotFillResult.Replayed"/> and charged nothing.
        /// `slot_version_stale` means the slot changed since it was read: the inventory is read again (and <see cref="Changed"/>
        /// raised) before the error reaches the game.
        /// </summary>
        public Task<SlotFillResult> FillSlotAsync(int index, string itemKey, string group = DefaultSlotGroup) => slots.FillAsync(index, itemKey, group);

        /// <summary>
        /// `POST /v1/me/economy/items/{key}/buy`: the player pays the item's price in currency. <paramref name="qty"/> (1 or more, default 1)
        /// is for a consumable item; a permanent item is bought once (`already_owned`). The call gets one request id; when its answer
        /// is lost it is sent again with the same id, so the server charges once and answers the stored result
        /// (<see cref="ItemBuyResult.Replayed"/>). The kept inventory is read again afterwards, so <see cref="Changed"/> shows the
        /// balance and the count as they are now.
        /// </summary>
        public Task<ItemBuyResult> BuyItemAsync(string itemKey, int? qty = null) => items.BuyAsync(itemKey, qty);

        /// <summary>
        /// `POST /v1/me/economy/items/{key}/consume`: the player uses up <paramref name="qty"/> of a consumable item they hold. Sent again
        /// with the same request id when its answer is lost, like <see cref="BuyItemAsync"/>; the kept inventory is read again afterwards.
        /// </summary>
        public Task<ItemConsumeResult> ConsumeAsync(string itemKey, int qty) => items.ConsumeAsync(itemKey, qty);

        // ── Real-money purchase (Steam) ───────────────────────────────────────

        /// <summary>`POST /v1/me/economy/purchases`: opens the purchase (the same <paramref name="requestId"/> answers the same purchase).</summary>
        public Task<Purchase> StartPurchaseAsync(string productKey, string offerId, string requestId, string? language = null) =>
            purchases.StartAsync(productKey, offerId, requestId, language);

        /// <summary>`POST …/authorization`: the Steam overlay's answer (MicroTxnAuthorizationResponse_t) for this purchase.</summary>
        public Task<Purchase> SendAuthorizationAsync(string purchaseId, string steamOrderId, bool authorized) => purchases.SendAuthorizationAsync(purchaseId, steamOrderId, authorized);

        /// <summary>`POST …/sync`: the server asks Steam and settles the purchase.</summary>
        public Task<Purchase> SyncPurchaseAsync(string purchaseId) => mobile.Active ? mobile.SyncAsync(purchaseId) : purchases.SyncAsync(purchaseId);

        /// <summary>`POST …/cancel`: the server asks Steam first; a purchase the player approved completes instead.</summary>
        public Task<Purchase> CancelPurchaseAsync(string purchaseId) => purchases.CancelAsync(purchaseId);

        /// <summary>
        /// The whole real-money purchase on Steam: opens it, waits for the overlay's answer, sends it, and follows a processing
        /// purchase for a minute. Ends with the purchase's final status, or <see cref="PurchaseStatuses.Pending"/> when the result is
        /// not known yet (the next launch settles it, <see cref="GetPurchasesAsync"/> reads it). `offer_changed` comes back to the game
        /// with the new offer (<c>Details["offer"]</c>) and is not tried again. One flow per player at a time: a second call while one
        /// runs is refused on the device with `purchase_in_progress`. When the player changes during the flow it ends with
        /// `context_changed` and Steam's answer is not sent with another player's sign-in.
        /// </summary>
        public Task<PurchaseResult> PurchaseAsync(string productKey, string offerId, string? language = null) =>
            mobile.Active ? mobile.PurchaseAsync(productKey, offerId, language) : purchases.PurchaseAsync(productKey, offerId, language);

        /// <summary>At a player's arrival: every purchase this device started and did not finish is found and the server asked to settle it.</summary>
        internal void StartRecovery()
        {
            if (mobile.Active)
            {
                Recovery = mobile.RecoverAsync();
                return;
            }
            var owner = subject();
            if (owner == null || !options.Game || options.Traits.Sale != PlatformSale.Overlay) return;
            var turn = generation();
            Recovery = recovery.RecoverAsync(owner, turn);
        }

        // ── Real-money purchase on a phone (App Store, Google Play) ───────────

        /// <summary>
        /// `PurchaseAsync`, `SyncPurchaseAsync` and the catalog also serve a phone's store: with a store bridge, <see cref="PurchaseAsync"/>
        /// opens the purchase on the server, buys in the store, sends the transaction and finishes it with the server's receipt, and ends
        /// `COMPLETED`, `CANCELED` (the player closed the store's sheet; nothing is sent), `AWAITING_APPROVAL` (the store waits for someone's
        /// approval) or `PENDING` (the next launch settles it). A transaction that got no receipt stays unfinished in the store and is sent
        /// again at every launch. Without a bridge they throw `platform_not_supported`; server codes such as `store_not_configured` come
        /// through unchanged so the game can show "purchases are not available yet".
        ///
        /// The store's own products (<see cref="CatalogProduct.StoreProductId"/>) with the store's prices.
        /// </summary>
        public async Task<IReadOnlyList<StoreProduct>> GetStoreProductsAsync()
        {
            mobile.Gate();
            var skus = new List<StoreSku>();
            foreach (var product in (await GetCatalogAsync()).Products)
                if (product.StoreProductId != null) skus.Add(MobileStore.SkuOf(product));
            return await mobile.ProductsAsync(skus);
        }

        /// <summary>The store's country; empty when it does not tell.</summary>
        public Task<string> GetStoreStorefrontAsync() => mobile.StorefrontAsync();

        /// <summary>
        /// Sends a store transaction for a purchase (`POST /v1/me/economy/purchases/:id/proof`) and, when the server's answer carries its
        /// receipt, finishes the transaction. <see cref="PurchaseAsync"/> does this itself; this is for a game that buys through its own store code.
        /// </summary>
        public Task<Purchase> SubmitStoreProofAsync(string purchaseId, StoreProof proof) => mobile.SubmitProofAsync(purchaseId, proof);

        /// <summary>Sends the store's unfinished and past transactions to the server (a new device, a reinstall) and finishes the ones it grants.</summary>
        public Task<IReadOnlyList<StoreRestoreEntry>> RestoreStorePurchasesAsync() => mobile.RestoreAsync();

        /// <summary>A purchase sold twice (<see cref="Purchase.Duplicate"/> action `REQUEST_REFUND`): opens the store's refund request, only on the player's action.</summary>
        public Task<Purchase> BeginStoreRefundRequestAsync(string purchaseId) => mobile.BeginRefundRequestAsync(purchaseId);
    }
}
