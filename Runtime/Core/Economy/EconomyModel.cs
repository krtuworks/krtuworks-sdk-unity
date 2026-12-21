#nullable enable
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>A purchase's status, as the server names it. A value this SDK does not know is passed on as it came.</summary>
    public static class PurchaseStatuses
    {
        public const string Starting = "STARTING";
        /// <summary>A phone's purchase opened on the server and not yet paid in the store.</summary>
        public const string AwaitingStore = "AWAITING_STORE";
        public const string AwaitingApproval = "AWAITING_APPROVAL";
        public const string Processing = "PROCESSING";
        public const string Completed = "COMPLETED";
        public const string Canceled = "CANCELED";
        public const string Expired = "EXPIRED";
        public const string Failed = "FAILED";
        /// <summary>The order was not completed. Show the player the support link (<see cref="Purchase.SupportUrl"/>).</summary>
        public const string NotCompleted = "NOT_COMPLETED";
        public const string RefundInProgress = "REFUND_IN_PROGRESS";
        public const string Refunded = "REFUNDED";
        /// <summary>A <see cref="PurchaseResult"/> only: the result is not known yet; read it later with <see cref="Economy.GetPurchasesAsync"/>.</summary>
        public const string Pending = "PENDING";

        /// <summary>Every status the server answers.</summary>
        public static readonly IReadOnlyList<string> All = new[] { Starting, AwaitingStore, AwaitingApproval, Processing, Completed, Canceled, Expired, Failed, NotCompleted, RefundInProgress, Refunded };

        /// <summary>The statuses a purchase flow ends with (Steam's approval, if any, is behind them).</summary>
        public static readonly IReadOnlyList<string> Final = new[] { Completed, Canceled, Expired, Failed, NotCompleted, Refunded, RefundInProgress };

        /// <summary>A purchase still on its way (the server can still settle it by asking Steam).</summary>
        public static bool InProgress(string status) => status == Starting || status == AwaitingApproval || status == Processing;
    }

    public sealed class EconomySlot
    {
        /// <summary>The slot group the slot is in: a slot is named by its group and its number.</summary>
        public string Group = Economy.DefaultSlotGroup;
        /// <summary>The number the player sees (1-64) inside its group.</summary>
        public int Index;
        /// <summary>Grows each time the slot is emptied; a fill names the version it read. Decimal text.</summary>
        public string EmptyVersion = "";
        /// <summary>`EMPTY`, `FILLED`, `IN_MATCH` (held by a match being settled) or `CLOSED` (past the capacity, emptied).</summary>
        public string State = "";
        /// <summary>Currency can fill it now.</summary>
        public bool Fillable;
        public string? Item;
        public string? InstanceId;
        /// <summary>
        /// A fill of this slot was sent and its terminal answer is not known yet (the result is pending): show "result pending" instead of
        /// "failed" or an empty slot. It clears when the answer is known; a fill left pending for more than 10 minutes is dropped.
        /// </summary>
        public bool PendingFill;
    }

    /// <summary>One slot group of the player: its capacity and every slot of it.</summary>
    public sealed class EconomySlotGroup
    {
        public string Key = "";
        public string Name = "";
        public int Capacity;
        public List<EconomySlot> Slots = new List<EconomySlot>();
    }

    public sealed class EconomyWallet
    {
        public string Currency = "";
        /// <summary>Decimal text: show it as it is and never do arithmetic on it as a number. It may be negative (a debt, e.g. after a refund of a purchase that granted currency).</summary>
        public string Balance = "";
    }

    public sealed class EconomySeason
    {
        public string Key = "";
        /// <summary>The season's name in the SDK's language (the English one where there is no translation).</summary>
        public string Name = "";
        /// <summary>An opaque key the game maps to its look; null for none.</summary>
        public string? Theme;
        public string StartsAt = "";
        public string EndsAt = "";
        public bool SalesOpen;
    }

    /// <summary>How many of one consumable item the player holds.</summary>
    public sealed class ItemStack
    {
        public string Item = "";
        public long Count;
    }

    /// <summary>What <see cref="Economy.BuyItemAsync"/> answers: the item bought, the wallet that paid and the count held afterwards.</summary>
    public sealed class ItemBuyResult
    {
        public string Item = "";
        public int Qty;
        public EconomyWallet? Wallet;
        /// <summary>How many of the item the player holds now.</summary>
        public long Count;
        /// <summary>True: this request id was bought before; nothing was charged now.</summary>
        public bool Replayed;
    }

    /// <summary>What <see cref="Economy.ConsumeAsync"/> answers: how many were used up and the count left.</summary>
    public sealed class ItemConsumeResult
    {
        public string Item = "";
        public int Consumed;
        public long Count;
        /// <summary>True: this request id consumed before; nothing was taken now.</summary>
        public bool Replayed;
    }

    public sealed class OwnedItem
    {
        public string Item = "";
        public string? Scope;
    }

    public sealed class PendingAbility
    {
        public string InstanceId = "";
        public string Item = "";
    }

    public sealed class EconomyInventory
    {
        /// <summary>False: new spending is off; what is owned, the slots and the balances still show.</summary>
        public bool Enabled;
        /// <summary>The capacity of the <c>default</c> slot group.</summary>
        public int Capacity;
        /// <summary>The slots of the <c>default</c> slot group; <see cref="SlotGroups"/> has every group's.</summary>
        public List<EconomySlot> Slots = new List<EconomySlot>();
        /// <summary>Every slot group of the app with its capacity and the player's slots in it.</summary>
        public List<EconomySlotGroup> SlotGroups = new List<EconomySlotGroup>();
        /// <summary>Slot items waiting for a free slot, oldest first.</summary>
        public List<PendingAbility> Pending = new List<PendingAbility>();
        public List<EconomyWallet> Wallets = new List<EconomyWallet>();
        /// <summary>The consumable items held in counts (an app without slots); only items with a count above zero.</summary>
        public List<ItemStack> Stacks = new List<ItemStack>();
        public List<OwnedItem> Owned = new List<OwnedItem>();
        /// <summary>The main track's running season: what <c>Seasons["main"]</c> holds.</summary>
        public EconomySeason? Season;
        /// <summary>The running season of every season track (null between two seasons of a track). <c>main</c> is always there.</summary>
        public Dictionary<string, EconomySeason?> Seasons = new Dictionary<string, EconomySeason?>();
        /// <summary>The key of the running season of every track, null between two seasons.</summary>
        public Dictionary<string, string?> CurrentSeasons = new Dictionary<string, string?>();
        public bool PurchaseBan;
        public string ServerTime = "";
        /// <summary>True for the copy kept on this device: for showing only, never for deciding what the player may do.</summary>
        public bool Stale;
    }

    public sealed class CatalogPrice
    {
        public string Currency = "";
        /// <summary>Show it with <see cref="CurrencyDecimals"/> decimals, never with the engine's own currency table.</summary>
        public long AmountMinor;
        public int CurrencyDecimals;
        /// <summary>`COUNTRY` or `CURRENCY_BASE`.</summary>
        public string Source = "";
    }

    public sealed class CatalogContent
    {
        public string Item = "";
        public string Name = "";
        /// <summary>`DURABLE`, `INSTANCE` or `CURRENCY`.</summary>
        public string Kind = "";
        public int Qty;
        /// <summary>A currency line (<see cref="Kind"/> `CURRENCY`): the currency it gives (<see cref="Item"/> is then empty); null on an item line.</summary>
        public string? Currency;
        /// <summary>A currency line: the amount of the currency given; null on an item line.</summary>
        public long? Amount;
        /// <summary>An item line: what the player gets instead of the item when they already hold it for good; null for none.</summary>
        public CatalogInstead? IfOwned;
    }

    public sealed class CatalogInstead
    {
        public string Currency = "";
        public long Amount;
        /// <summary>The currency's name.</summary>
        public string Name = "";
    }

    public sealed class CatalogProduct
    {
        public string Key = "";
        public string Name = "";
        /// <summary>What the store sells it as: CONSUMABLE, NON_CONSUMABLE, DLC (one-time, permanent) or SUBSCRIPTION (its contents again every period).</summary>
        public string Type = "";
        /// <summary>A subscription's billing period (P1M, P1Y, ...); null on any other product.</summary>
        public string? Period;
        /// <summary>A subscription product: the player's subscription state (ACTIVE, CANCELED, TRIAL_NO_ACCESS, GRACE, BILLING_RETRY, EXPIRED; ACTIVE and CANCELED have access; TRIAL_NO_ACCESS is a store free trial whose product gives nothing during the trial, with no access and a null end of access); null when they never had one.</summary>
        public string? SubscriptionState;
        /// <summary>The end of the paid period in force while there is access (ISO time), else null.</summary>
        public string? SubscriptionAccessUntil;
        /// <summary>A subscription product: whether the subscription renews at the end of the paid period (false once the player cancelled it); null on any other product.</summary>
        public bool? SubscriptionAutoRenew;
        public bool SeasonBound;
        /// <summary>The season track a season-bound product sells on (<c>main</c> unless the studio put it on another); null when it is not season-bound.</summary>
        public string? SeasonTrack;
        public List<CatalogContent> Contents = new List<CatalogContent>();
        public string? OfferId;
        public CatalogPrice? Price;
        public bool Available;
        /// <summary>Why the product cannot be bought now (null when it can), e.g. `platform_not_supported`, `already_owned`, `purchase_in_progress`.</summary>
        public string? Unavailable;
        /// <summary>The product in the platform's store; null where no store sells it.</summary>
        public string? StoreProductId;
        /// <summary>The server's `storeExtras` of the product: the store's own words (an offer the product is sold with), which only the store's bridge reads; the core hands them over unchanged. Null when there are none.</summary>
        public JObject? StoreExtras;
    }

    public sealed class TokenPrice
    {
        public string Currency = "";
        public long Amount;
    }

    public sealed class CatalogItem
    {
        public string Key = "";
        public string Name = "";
        public string Kind = "";
        /// <summary>What currency buys it for; null when currency does not buy it.</summary>
        public TokenPrice? Price;
    }

    public sealed class EconomyCatalog
    {
        public List<CatalogProduct> Products = new List<CatalogProduct>();
        public List<CatalogItem> Items = new List<CatalogItem>();
        public string ServerTime = "";
    }

    public sealed class PurchaseGrant
    {
        /// <summary>The item given; empty on a currency entry.</summary>
        public string Item = "";
        public string? Scope;
        public List<string> InstanceIds = new List<string>();
        /// <summary>How many of the item, when the server says; null otherwise.</summary>
        public int? Qty;
        /// <summary>A currency entry: the currency given; null on an item entry.</summary>
        public string? Currency;
        /// <summary>A currency entry: the amount given; null on an item entry.</summary>
        public long? Amount;
        /// <summary>A currency entry paid in place of an item (the player already held it for good): that item's key; null otherwise.</summary>
        public string? InsteadOf;
    }

    public sealed class Purchase
    {
        public string Id = "";
        public string RequestId = "";
        public string SteamOrderId = "";
        /// <summary>One of <see cref="PurchaseStatuses.All"/>, or a newer value this SDK does not know.</summary>
        public string Status = "";
        public string Product = "";
        public string Name = "";
        public string Currency = "";
        public long AmountMinor;
        public int CurrencyDecimals;
        public string CreatedAt = "";
        /// <summary>Why an ordinary failure failed; null otherwise.</summary>
        public string? Failure;
        /// <summary>`NOT_COMPLETED` only: the order was not completed, show the player this support link.</summary>
        public string? SupportUrl;
        public List<PurchaseGrant>? Granted;
        /// <summary>A phone purchase only: the store and its product.</summary>
        public PurchaseStore? Store;
        /// <summary>A phone purchase only: set when the same product was also sold by another store.</summary>
        public PurchaseDuplicate? Duplicate;
    }

    public sealed class SlotFillResult
    {
        public EconomySlot Slot = new EconomySlot();
        public EconomyWallet? Wallet;
        public string InstanceId = "";
        /// <summary>True: this slot version was filled before; nothing was charged now.</summary>
        public bool Replayed;
    }

    /// <summary>How <see cref="Economy.PurchaseAsync"/> ended.</summary>
    public sealed class PurchaseResult
    {
        /// <summary>One of <see cref="PurchaseStatuses.Final"/>, or <see cref="PurchaseStatuses.Pending"/>: not known yet.</summary>
        public string Outcome = "";
        /// <summary>The purchase as last read; null when no answer named it.</summary>
        public Purchase? Purchase;
    }
}
