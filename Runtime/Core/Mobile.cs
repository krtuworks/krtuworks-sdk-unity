#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

// The platform seams: what a platform's own store, ad networks and game identity give the SDK. The core is plain C# and
// knows none of their SDKs or names; a module implements these three interfaces over a store, an ad network or a game
// identity and hands them to KrtuworksOptions. A bridge method may take as long as the platform needs; one that needs the main
// thread hops to it itself.

namespace Krtuworks
{
    // ── Store ───────────────────────────────────────────────────────────────

    /// <summary>
    /// A store transaction as the store hands it over. <see cref="Store"/> names the store; <see cref="Wire"/> is the store's own
    /// proof of the payment in the shape the server takes it (its `proof` member), built by the store's bridge from what the store gave.
    /// </summary>
    public sealed class StoreProof
    {
        public string Store = "";
        public string TransactionId = "";
        public string ProductId = "";
        public JObject Wire = new JObject();
    }

    /// <summary>One stretch of the price a subscription offer charges, in the order the store applies them: a free trial, an introductory price, the recurring price. The text is the store's, in the player's currency.</summary>
    public sealed class StorePricePhase
    {
        public string LocalizedPrice = "";
        public string? Currency;
        public long PriceMicros;
        /// <summary>The length of one billing period, ISO 8601 (`P7D`, `P1W`, `P1M`, `P1Y`).</summary>
        public string Period = "";
        /// <summary>How many billing periods the phase lasts; 0 when it repeats until the player cancels.</summary>
        public int Cycles = 1;
        public bool RepeatsUntilCancelled;
    }

    /// <summary>
    /// A product as the store shows it: the price is the store's, in the player's currency. For a subscription <see cref="LocalizedPrice"/>, <see cref="Currency"/> and
    /// <see cref="PriceMicros"/> are the recurring price and <see cref="Phases"/> the whole offer the purchase will check out with (its last phase is the recurring price);
    /// <see cref="Phases"/> stays empty for a one-time product, and on the App Store holds the introductory offer only where the player is eligible for it.
    /// </summary>
    public sealed class StoreProduct
    {
        public string Id = "";
        public string Title = "";
        public string LocalizedPrice = "";
        public string? Currency;
        public long? PriceMicros;
        public IReadOnlyList<StorePricePhase> Phases = Array.Empty<StorePricePhase>();
    }

    /// <summary>
    /// A product the store is asked about: its store id, whether the catalog sells it as a subscription (false when only an order names
    /// it), and <see cref="Extras"/>, the server's own words about the product for this store (an offer to buy it with, a plan to replace).
    /// The core never reads them: the store's bridge does.
    /// </summary>
    public sealed class StoreSku
    {
        public string Id = "";
        public bool Subscription;
        public JObject? Extras;
    }

    public enum StorePurchaseKind
    {
        /// <summary>The store took the payment: <see cref="StorePurchase.Proof"/> is set.</summary>
        Purchased,
        /// <summary>Waiting for someone else's approval (a parent, a slow payment method); the transaction arrives later through <see cref="IMobileStoreBridge.ListUnfinishedAsync"/>.</summary>
        Pending,
        /// <summary>The player closed the store's sheet.</summary>
        Cancelled,
        /// <summary>The store could not complete it.</summary>
        Failed,
    }

    public sealed class StorePurchase
    {
        public StorePurchaseKind Kind = StorePurchaseKind.Failed;
        public StoreProof? Proof;
        /// <summary>For Failed: what the store said (log text, never shown to the player as is), or, when <see cref="Code"/> is set, plain words for the player.</summary>
        public string Reason = "";
        /// <summary>For Failed: set when the bridge refused the purchase for a reason the game can act on (<c>subscription_other_account</c>: the subscription to replace was bought with another store account; <c>subscription_other_player</c>: it belongs to another account of the game on this store account; <c>subscription_not_known_yet</c>: it may be this account's but the server has not read it yet, try again shortly); the purchase then ends with an exception of this code and <see cref="Reason"/> as its message.</summary>
        public string? Code;
    }

    /// <summary>
    /// What the server wrote when it granted a purchase. Only the SDK makes one, and only from the server's answer, so a bridge
    /// cannot finish a transaction the server did not grant: <see cref="IMobileStoreBridge.FinishAsync"/> asks for it. <see cref="GrantId"/> is
    /// empty when the server settled the transaction for good without granting it (an App Store transaction it will never grant).
    /// </summary>
    public sealed class ServerGrantReceipt
    {
        public string GrantId { get; }

        internal ServerGrantReceipt(string grantId) => GrantId = grantId;
    }

    /// <summary>
    /// The platform's store. The SDK buys through it, sends the transaction to the server and calls <see cref="FinishAsync"/> ONLY with the
    /// server's receipt: a transaction the store still shows as unfinished is the proof the server has not granted it yet, and is sent
    /// again at the next launch (the server answers the same receipt). An implementation must keep a purchased transaction
    /// unfinished until FinishAsync (StoreKit 2: do not call Transaction.finish; Play Billing: do not acknowledge or consume: the
    /// server acknowledges a Google purchase itself).
    /// </summary>
    public interface IMobileStoreBridge
    {
        /// <summary>The store's country (`USA`), or empty when it does not tell.</summary>
        Task<string> StorefrontAsync();

        /// <summary>The products of <paramref name="skus"/> the store knows, with the store's own prices.</summary>
        Task<IReadOnlyList<StoreProduct>> ListProductsAsync(IReadOnlyList<StoreSku> skus);

        /// <summary>
        /// How the store's transactions end: true when the app finishes them (StoreKit: Transaction.finish, which the SDK asks for with
        /// the server's receipt or its say-so that the outcome is recorded), false when the server settles them (Play: the server acknowledges
        /// the purchase, and the app's <see cref="FinishAsync"/> has nothing to do).
        /// </summary>
        bool AppFinishes { get; }

        /// <summary>
        /// Opens the store's purchase for <paramref name="sku"/>. The bridge reads the store's own part of the sku and refuses (a Failed result, nothing opened) what it cannot do
        /// exactly as named: it never buys something other than what the server named. A purchase that waits for someone's approval ends as
        /// <see cref="StorePurchaseKind.Pending"/>: the transaction arrives later through <see cref="ListUnfinishedAsync"/>. <paramref name="accountToken"/> is the server's per-order token
        /// (StoreKit's appAccountToken, a UUID, or Play Billing's obfuscatedAccountId: the same text).
        /// </summary>
        Task<StorePurchase> PurchaseAsync(StoreSku sku, string accountToken);

        /// <summary>The transactions the store paid and the app has not finished.</summary>
        Task<IReadOnlyList<StoreProof>> ListUnfinishedAsync();

        /// <summary>
        /// Every transaction the store knows for this player, finished or not (StoreKit's Transaction.all; Google: the purchases the
        /// player owns), for restoring on a new device. Empty when the store keeps no history: unfinished ones come from
        /// <see cref="ListUnfinishedAsync"/>.
        /// </summary>
        Task<IReadOnlyList<StoreProof>> ListHistoryAsync();

        /// <summary>The server granted <paramref name="proof"/>: finish the store transaction.</summary>
        Task FinishAsync(StoreProof proof, ServerGrantReceipt receipt);

        /// <summary>
        /// Opens the store's own refund request for the transaction (StoreKit's beginRefundRequest). Only on the player's action.
        /// <see cref="StoreRefundStatus.Cancelled"/> when the player closed the sheet without asking; a sheet that could not open throws.
        /// </summary>
        Task<StoreRefundStatus> BeginRefundRequestAsync(string transactionId);
    }

    /// <summary>One transaction's answer to a restore: <see cref="Outcome"/> is GRANTED, ALREADY, PENDING, REVIEW or REJECTED.</summary>
    /// <summary>How the store's refund request sheet ended.</summary>
    public enum StoreRefundStatus
    {
        /// <summary>The player sent the request to the store.</summary>
        Success,
        /// <summary>The player closed the sheet without sending it.</summary>
        Cancelled,
    }

    public sealed class StoreRestoreEntry
    {
        public int Index;
        public string Outcome = "";
        public string? PurchaseId;
        public string? Reason;
    }

    /// <summary>The store side of a store purchase: the store, the product it sells and the token the order carries in the store's own purchase.</summary>
    public sealed class PurchaseStore
    {
        public string Store = "";
        public string ProductId = "";
        public string AccountToken = "";
        /// <summary>The `extras` of the order's `store` object: the store's own words (an offer, a plan to replace) the store's bridge reads. The core reads none of it; null when there are none.</summary>
        public JObject? Extras;
    }

    /// <summary>A second sale of the same product by another store: what the server does about it. `REQUEST_REFUND`: the player may ask the store for the money back.</summary>
    public sealed class PurchaseDuplicate
    {
        public string Action = "";
        public string? TransactionId;
    }

    // ── Ads ─────────────────────────────────────────────────────────────────

    /// <summary>The ad network's consent (the user messaging platform) state.</summary>
    public enum AdConsent
    {
        /// <summary>Not read yet.</summary>
        Unknown,
        /// <summary>Ads need the player's answer first.</summary>
        Required,
        /// <summary>The player answered; ads may be requested.</summary>
        Obtained,
        /// <summary>The player's region needs no answer.</summary>
        NotRequired,
    }

    public enum AdShowKind
    {
        Shown,
        Failed,
    }

    public sealed class AdShow
    {
        public AdShowKind Kind = AdShowKind.Failed;
        /// <summary>For Failed: what the ad network said (log text).</summary>
        public string Reason = "";
    }

    /// <summary>
    /// One ad network's bridge. A placement is shown through the bridge whose <see cref="Network"/> is the placement's; the consent of the
    /// network belongs to its bridge. An ad that cannot be shown is a result (Failed), never an exception.
    /// </summary>
    public interface IAdsBridge
    {
        /// <summary>The network this bridge shows ads of, as the server names it on a placement (`ADMOB`).</summary>
        string Network { get; }

        Task<AdConsent> ConsentAsync();

        /// <summary>
        /// Refreshes the consent information from the network (always, even when the player answered before) and shows the consent form
        /// only when the refreshed information says the player has to answer; gives the state afterwards.
        /// </summary>
        Task<AdConsent> RequestConsentAsync();

        /// <summary>Whether the network's consent rules require the game to offer a privacy options entry (the refreshed information says so).</summary>
        Task<bool> PrivacyOptionsRequiredAsync();

        /// <summary>Shows the network's privacy options form, where the player changes the consent answer. True when the form was shown.</summary>
        Task<bool> ShowPrivacyOptionsAsync();

        /// <summary>Shows a full-screen ad and completes when it is closed (or could not be shown).</summary>
        /// <param name="placement">The game's placement name.</param>
        /// <param name="adUnit">The ad unit the server named for the session's platform; null when it named none, and the bridge then falls back to the unit of its own settings for the placement.</param>
        /// <param name="nonPersonalized">True when the server allows only ads that are not personalized for this player: the request must ask the network for them.</param>
        Task<AdShow> ShowInterstitialAsync(string placement, string? adUnit, bool nonPersonalized);

        /// <summary>
        /// Shows a rewarded ad. <paramref name="adUnit"/> is the ad unit the server's ticket names (the unit its verified callback must
        /// match); null only when the ticket named none, and the bridge then falls back to the unit of its own settings for the placement.
        /// <paramref name="customData"/> and <paramref name="userId"/> go to the network's server-side verification options unchanged;
        /// <paramref name="nonPersonalized"/> is as for <see cref="ShowInterstitialAsync"/>.
        /// </summary>
        Task<AdShow> ShowRewardedAsync(string placement, string? adUnit, string customData, string userId, bool nonPersonalized);
    }

    /// <summary>Where a banner sits on the screen.</summary>
    public enum BannerPosition
    {
        Top,
        Bottom,
    }

    /// <summary>Why the app asks for an app-open ad: the process just started, or the app came back to the foreground.</summary>
    public enum AppOpenTrigger
    {
        ColdStart,
        Foreground,
    }

    /// <summary>What the bridges can show: one ad network and the formats (`FULLSCREEN`, `REWARDED`, `APP_OPEN`, `BANNER`) its bridge serves.</summary>
    public sealed class AdCapability
    {
        public string Network = "";
        public List<string> Formats = new List<string>();
    }

    /// <summary>
    /// A network's bridge for the app-open and banner formats, next to <see cref="IAdsBridge"/>. A bridge that is only an
    /// <see cref="IAdsBridge"/> shows full-screen and rewarded ads; <see cref="Ads"/> treats a placement of any other format as no fill (never an error).
    /// </summary>
    public interface IAdsFormatsBridge : IAdsBridge
    {
        /// <summary>The formats this bridge serves.</summary>
        IReadOnlyList<string> Formats { get; }

        /// <summary>Shows an app-open ad and completes when it is closed (or could not be shown). <paramref name="adUnit"/> is the unit the server named; null: the bridge's settings unit for the placement.</summary>
        Task<AdShow> ShowAppOpenAsync(string placement, string? adUnit, bool nonPersonalized);

        /// <summary>Creates the placement's banner (an anchored adaptive banner as wide as the screen) and shows it; a banner of the placement shown already is replaced.</summary>
        Task<AdShow> ShowBannerAsync(string placement, string? adUnit, BannerPosition position, bool nonPersonalized);

        /// <summary>Hides the placement's banner without destroying it; false when it has none.</summary>
        Task<bool> HideBannerAsync(string placement);

        /// <summary>Removes the placement's banner; false when it has none.</summary>
        Task<bool> DestroyBannerAsync(string placement);

        /// <summary>Lays every banner out again for the screen size now (a rotation, a window resize).</summary>
        Task RelayoutBannersAsync();

        /// <summary>The impressions the network counted for the placement's banner since the last call, then forgotten.</summary>
        Task<int> TakeBannerImpressionsAsync(string placement);
    }

    // ── Game identity ───────────────────────────────────────────────────────

    /// <summary>
    /// A game identity's proof of who is playing: <see cref="Provider"/> names the identity service (`GAME_CENTER`, `PLAY_GAMES`),
    /// <see cref="Proof"/> is the proof object itself (the `proof` of a sign-in grant) and <see cref="Key"/> the name a session open wraps it under
    /// (`platformProof` is `{ "<Key>": <Proof> }`).
    /// </summary>
    public sealed class PlatformIdentityProof
    {
        public string Provider = "";
        public string Key = "";
        public JObject Proof = new JObject();

        /// <summary>The proof as a session open sends it.</summary>
        internal JObject ForSession() => new JObject { [Key] = Proof };
    }

    /// <summary>The platform's game identity. The proof is made fresh at each session open and is single use at the server.</summary>
    public interface IPlatformIdentityBridge
    {
        /// <summary>
        /// A fresh proof, or null when the player is not signed in to the game service (the session then opens without one). A service that
        /// signs the player in as the app starts may be waited for a little; <paramref name="cancel"/> ends the wait when the client shuts down.
        /// </summary>
        Task<PlatformIdentityProof?> GetProofAsync(CancellationToken cancel = default);
    }

    /// <summary>
    /// The platform's attestation that the game is a genuine copy on a genuine device (App Attest, Play Integrity), for the studio's server to
    /// pass on. The SDK asks the server for a one-time challenge and the bridge binds its proof to it; a platform whose proof uses a device key
    /// keeps that key itself.
    /// </summary>
    public interface IDeviceProofBridge
    {
        /// <summary>The device key this install's proofs are made with, or null when the platform uses none or none is made yet.</summary>
        Task<string?> KeyIdAsync(CancellationToken cancel = default);

        /// <summary>
        /// The platform's proof members bound to <paramref name="challenge"/>. <paramref name="keyKnown"/> is the server's word on the key of
        /// <see cref="KeyIdAsync"/> (null when no key was named): false means the bridge makes and registers a new key with this proof.
        /// </summary>
        Task<JObject> ProveAsync(string challenge, bool? keyKnown, CancellationToken cancel = default);
    }

    // ── Ads: what the server says ───────────────────────────────────────────

    /// <summary>Which ads the server allows this player: by age, none under 13 or when the age is unknown, ads that are not personalized for 13 to 17.</summary>
    public enum AdMode
    {
        /// <summary>No ad is shown. Also what a missing or unknown server value reads as.</summary>
        Off,
        NonPersonalized,
        Standard,
    }

    /// <summary>What a rewarded placement gives: an amount of a currency, or a count of an item.</summary>
    public sealed class AdReward
    {
        /// <summary>Set for a currency reward.</summary>
        public string? Currency;
        public long Amount;
        /// <summary>Set for an item reward.</summary>
        public string? Item;
        public int Qty;
    }

    /// <summary>One placement of the app as this session may be shown it.</summary>
    public sealed class AdPlacementStatus
    {
        public string Placement = "";
        /// <summary>`FULLSCREEN` (shown at a moment the game reports), `REWARDED` (shown when the player asks), `APP_OPEN` (shown when the app opens) or `BANNER` (a strip of the screen). A value this SDK does not know is passed on as it came.</summary>
        public string Type = "";
        /// <summary>The same decision a moment or a ticket asks: false means an ad asked for now is refused.</summary>
        public bool Available;
        /// <summary>Rewarded placements: `FIXED` (the player asks, the reward is fixed) or `BOOST` (the app's server announces a reward the player may increase).</summary>
        public string? RewardKind;
        /// <summary>A `FIXED` placement's reward; null otherwise.</summary>
        public AdReward? Reward;
        /// <summary>A limited `FIXED` placement: the rewards left today; null when it has no daily limit.</summary>
        public int? RemainingToday;
        /// <summary>The ad network that shows the placement (`ADMOB`); empty when the server named none, which no bridge serves.</summary>
        public string Network = "";
        /// <summary>The ad unit of this session's platform; null when the placement has none.</summary>
        public string? Unit;
        /// <summary>An `APP_OPEN` placement: the least hours between two of its ads; null for the other formats.</summary>
        public int? IntervalHours;
        /// <summary>True when the capabilities this build reported do not include the placement's network and format.</summary>
        public bool Unsupported;
    }

    /// <summary>A boost the app's server announced and the player has not started yet: <see cref="Ads.ShowBoostAsync"/> starts it.</summary>
    public sealed class AdOffer
    {
        public string TicketId = "";
        /// <summary>The server's operation id the boost belongs to (for a match boost `match:<id>:seat:<n>`); empty when the server sent none.</summary>
        public string Ref = "";
        public string Placement = "";
        public string Kind = "";
        /// <summary>The extra reward the ad gives.</summary>
        public AdReward Reward = new AdReward();
        /// <summary>The ad must be started before this time (ISO).</summary>
        public string StartBy = "";
    }

    public enum AdTicketState
    {
        /// <summary>A state this SDK version does not know.</summary>
        Unknown,
        /// <summary>Issued and claimed; the ad is being shown or its confirmation has not reached the server yet.</summary>
        Claimed,
        /// <summary>The reward was paid.</summary>
        Paid,
        /// <summary>The reward will not be paid.</summary>
        Forfeit,
        /// <summary>Issued and not claimed yet.</summary>
        Issued,
    }

    /// <summary>`GET /v1/me/ads/rewarded/{ticketId}`: where a rewarded ad's ticket stands, read from the server (a balance change is not evidence of this ticket's payment).</summary>
    public sealed class AdTicket
    {
        public string TicketId = "";
        public string Placement = "";
        public string Kind = "";
        public AdTicketState State = AdTicketState.Unknown;
        /// <summary>What the ticket pays.</summary>
        public AdReward Reward = new AdReward();
        /// <summary>The server's operation id of the ticket; null when the server sent none.</summary>
        public string? Ref;
        /// <summary>The ad must be started before this time (ISO).</summary>
        public string StartBy = "";
        /// <summary>When the reward was paid (ISO); null until it is.</summary>
        public string? PaidAt;
    }

    /// <summary>`GET /v1/me/ads`: whether this player sees ads, what exempts them, the placements and the boost offers.</summary>
    public sealed class AdsStatus
    {
        public bool Enabled;
        public bool PlatformEligible;
        public AdMode Mode = AdMode.Off;
        public bool AdFree;
        public bool SeasonPass;
        public List<AdPlacementStatus> Placements = new List<AdPlacementStatus>();
        public List<AdOffer> Offers = new List<AdOffer>();
        public string ServerTime = "";
    }

    public enum AdOutcome
    {
        Shown,
        /// <summary>The right was taken and the ad could not be shown; it is not given back.</summary>
        Failed,
        /// <summary>Nothing was shown and no right was taken (not due, not available, taken elsewhere, exempt, no consent, no bridge, no answer).</summary>
        Unavailable,
    }

    public sealed class AdResult
    {
        public AdOutcome Outcome = AdOutcome.Unavailable;
        /// <summary>Why it is not Shown (a server code like `ad_already_shown` or `daily_cap_reached`, or `consent`, `no_bridge`, `no_answer`, `no_show`).</summary>
        public string Reason = "";
        /// <summary>A rewarded ad: the ticket the ad was claimed with (the reward is paid when the ad network confirms the ad to the server); null otherwise.</summary>
        public string? TicketId;
        /// <summary>A rewarded ad: the server's operation id of the ticket (the same value as <see cref="AdOffer.Ref"/>); null when the server sent none.</summary>
        public string? Ref;
        /// <summary>A rewarded ad: what the ticket pays; null otherwise.</summary>
        public AdReward? Reward;
    }
}
