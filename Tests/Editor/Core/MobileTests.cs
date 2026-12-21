#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>
    /// The phone's store, ads and game identity against the fake server and fake bridges: a purchase is finished in the store only with
    /// the server's receipt, a lost answer is sent again, an unfinished transaction is settled at the next launch, an ad's right is
    /// claimed once and an ad that cannot show is a result.
    /// </summary>
    public class MobileTests
    {
        const string Terms = "TERMS:v1 PRIVACY:v2";
        const string StoreProductId = "com.test.pass";
        const string SessionId = "ses_aaaaaaaaaaaaaaaaaaaa";
        const string TicketId = "adt_aaaaaaaaaaaaaaaaaaaa";
        const string Guest = "pw_guest_aaaaaaaaaaaa";
        const string PlatformGrant = "urn:krtuworks:params:oauth:grant-type:platform-identity";
        static readonly string Offer = new string('a', 64);

        /// <summary>What happened, in order, on the server and in the bridges: the tests read the order off it.</summary>
        sealed class Log
        {
            readonly List<string> lines = new List<string>();

            internal void Add(string line)
            {
                lock (lines) lines.Add(line);
            }

            internal List<string> All()
            {
                lock (lines) return lines.ToList();
            }

            internal int Count(string prefix) => All().Count(l => l.StartsWith(prefix, StringComparison.Ordinal));

            internal int At(string prefix) => All().FindIndex(l => l.StartsWith(prefix, StringComparison.Ordinal));
        }

        sealed class FakeStore : IMobileStoreBridge
        {
            readonly Log log;
            /// <summary>Who finishes the store's transactions: true as StoreKit (the app does), false as Play (the server does).</summary>
            public bool AppFinishes { get; set; } = true;
            internal readonly object Gate = new object();
            /// <summary>What the next purchases do, in order; an empty script buys.</summary>
            internal readonly List<StorePurchase> Script = new List<StorePurchase>();
            internal readonly List<StoreProof> Open = new List<StoreProof>();
            internal readonly List<StoreProof> History = new List<StoreProof>();
            internal readonly List<(string Product, string Token)> Asked = new List<(string, string)>();
            internal readonly List<StoreSku> AskedSkus = new List<StoreSku>();
            internal readonly List<StoreSku> ListedSkus = new List<StoreSku>();
            internal readonly List<string> Refunds = new List<string>();
            internal bool ThrowOnFinish;
            /// <summary>Listing the unfinished transactions fails.</summary>
            internal bool ListThrows;
            /// <summary>How the next refund sheets end, in order; an empty script is a request the player sent. A sheet that fails throws.</summary>
            internal readonly List<StoreRefundStatus> RefundScript = new List<StoreRefundStatus>();
            internal bool RefundThrows;
            int sequence;

            internal FakeStore(Log log) => this.log = log;

            public Task<string> StorefrontAsync() => Task.FromResult("USA");

            public Task<IReadOnlyList<StoreProduct>> ListProductsAsync(IReadOnlyList<StoreSku> skus)
            {
                lock (Gate) ListedSkus.AddRange(skus);
                return Task.FromResult<IReadOnlyList<StoreProduct>>(skus.Select(sku => new StoreProduct { Id = sku.Id, Title = "Season pass", LocalizedPrice = "$4.99", Currency = "USD", PriceMicros = 4_990_000 }).ToList());
            }

            public Task<StorePurchase> PurchaseAsync(StoreSku sku, string accountToken)
            {
                var productId = sku.Id;
                log.Add("bridge.purchase");
                lock (Gate)
                {
                    Asked.Add((productId, accountToken));
                    AskedSkus.Add(sku);
                    StorePurchase result;
                    if (Script.Count > 0)
                    {
                        result = Script[0];
                        Script.RemoveAt(0);
                    }
                    else result = new StorePurchase { Kind = StorePurchaseKind.Purchased, Proof = MakeProof(productId) };
                    if (result.Kind == StorePurchaseKind.Purchased && result.Proof != null) Open.Add(result.Proof);
                    return Task.FromResult(result);
                }
            }

            public Task<IReadOnlyList<StoreProof>> ListUnfinishedAsync()
            {
                if (ListThrows) throw new InvalidOperationException("the store cannot list");
                lock (Gate) return Task.FromResult<IReadOnlyList<StoreProof>>(Open.ToList());
            }

            public Task<IReadOnlyList<StoreProof>> ListHistoryAsync()
            {
                lock (Gate) return Task.FromResult<IReadOnlyList<StoreProof>>(History.ToList());
            }

            public Task FinishAsync(StoreProof proof, ServerGrantReceipt receipt)
            {
                log.Add($"finish:{proof.TransactionId}:{receipt.GrantId}");
                if (ThrowOnFinish) throw new InvalidOperationException("store unavailable");
                lock (Gate) Open.RemoveAll(p => p.TransactionId == proof.TransactionId);
                return Task.CompletedTask;
            }

            public Task<StoreRefundStatus> BeginRefundRequestAsync(string transactionId)
            {
                lock (Gate)
                {
                    Refunds.Add(transactionId);
                    if (RefundThrows) throw new KrtuworksException("refund_unavailable", "no sheet");
                    var status = StoreRefundStatus.Success;
                    if (RefundScript.Count > 0)
                    {
                        status = RefundScript[0];
                        RefundScript.RemoveAt(0);
                    }
                    return Task.FromResult(status);
                }
            }

            internal StoreProof MakeProof(string productId)
            {
                var id = $"tx{Interlocked.Increment(ref sequence)}";
                return new StoreProof { Store = "APP_STORE", TransactionId = id, ProductId = productId, Wire = new JObject { ["store"] = "APP_STORE", ["signedTransaction"] = id } };
            }

            internal int Unfinished
            {
                get { lock (Gate) return Open.Count; }
            }

            internal int BoughtTimes
            {
                get { lock (Gate) return Asked.Count; }
            }
        }

        sealed class FakeAds : IAdsFormatsBridge
        {
            public string Network { get; set; } = "ADMOB";
            /// <summary>The formats this bridge serves; the tests narrow it.</summary>
            public IReadOnlyList<string> Formats { get; set; } = new List<string> { "FULLSCREEN", "REWARDED", "APP_OPEN", "BANNER" };
            internal readonly List<string[]> AppOpens = new List<string[]>();
            internal readonly List<string[]> BannerShows = new List<string[]>();
            internal readonly List<string> BannerCalls = new List<string>();
            internal int Relayouts;
            internal int PendingImpressions;
            /// <summary>Runs while the network loads a banner: the player may sign out meanwhile.</summary>
            internal Func<Task>? WhileShowingBanner;
            /// <summary>The network's own failures: counting a banner's impressions, taking a banner down.</summary>
            internal bool CountFails;
            internal bool DestroyFails;
            /// <summary>1 while an ad is on screen: a second full-screen request while it is up is a fault of the SDK.</summary>
            internal int OnScreen;
            internal int OverlapSeen;
            internal TaskCompletionSource<bool>? Hold;

            async Task<AdShow> Screen(Action record)
            {
                if (Interlocked.Increment(ref OnScreen) > 1) Interlocked.Increment(ref OverlapSeen);
                try
                {
                    record();
                    if (Hold != null) await Hold.Task;
                    return new AdShow { Kind = Fails ? AdShowKind.Failed : AdShowKind.Shown, Reason = Fails ? "no fill" : "" };
                }
                finally { Interlocked.Decrement(ref OnScreen); }
            }

            public Task<AdShow> ShowAppOpenAsync(string placement, string? adUnit, bool nonPersonalized) =>
                Screen(() => { lock (Rewarded) AppOpens.Add(new[] { placement, adUnit ?? "<none>" }); });

            public async Task<AdShow> ShowBannerAsync(string placement, string? adUnit, BannerPosition position, bool nonPersonalized)
            {
                if (WhileShowingBanner != null) await WhileShowingBanner();
                lock (Rewarded) BannerShows.Add(new[] { placement, adUnit ?? "<none>", position.ToString() });
                return new AdShow { Kind = Fails ? AdShowKind.Failed : AdShowKind.Shown, Reason = Fails ? "no fill" : "" };
            }

            public Task<bool> HideBannerAsync(string placement)
            {
                lock (Rewarded) BannerCalls.Add("hide:" + placement);
                return Task.FromResult(true);
            }

            public Task<bool> DestroyBannerAsync(string placement)
            {
                lock (Rewarded) BannerCalls.Add("destroy:" + placement);
                if (DestroyFails) throw new InvalidOperationException("the network could not take it down");
                return Task.FromResult(true);
            }

            public Task RelayoutBannersAsync()
            {
                Interlocked.Increment(ref Relayouts);
                return Task.CompletedTask;
            }

            public Task<int> TakeBannerImpressionsAsync(string placement) =>
                CountFails ? throw new KrtuworksException("bridge_failed", "the network could not count") : Task.FromResult(Interlocked.Exchange(ref PendingImpressions, 0));

            internal AdConsent State = AdConsent.Obtained;
            /// <summary>What the form leaves the state as.</summary>
            internal AdConsent AfterForm = AdConsent.Obtained;
            /// <summary>How often the consent information was refreshed, and how often that showed the form (only a state that still needs the player's answer does).</summary>
            internal int Refreshes;
            internal int Forms;
            internal bool PrivacyRequired;
            internal int PrivacyForms;
            internal int Interstitials;
            /// <summary>The ad unit of each full-screen show, in order ("<none>" when the server named none).</summary>
            internal readonly List<string> InterstitialUnits = new List<string>();
            internal bool Fails;
            internal readonly List<string[]> Rewarded = new List<string[]>();
            /// <summary>The non-personalized flag of each show, interstitial and rewarded, in order.</summary>
            internal readonly List<bool> Flags = new List<bool>();

            public Task<AdConsent> ConsentAsync() => Task.FromResult(State);

            public Task<AdConsent> RequestConsentAsync()
            {
                Refreshes++;
                if (State == AdConsent.Required)
                {
                    Forms++;
                    State = AfterForm;
                }
                return Task.FromResult(State);
            }

            public Task<bool> PrivacyOptionsRequiredAsync() => Task.FromResult(PrivacyRequired);

            public Task<bool> ShowPrivacyOptionsAsync()
            {
                PrivacyForms++;
                return Task.FromResult(true);
            }

            public Task<AdShow> ShowInterstitialAsync(string placement, string? adUnit, bool nonPersonalized)
            {
                Interstitials++;
                lock (Rewarded)
                {
                    InterstitialUnits.Add(adUnit ?? "<none>");
                    Flags.Add(nonPersonalized);
                }
                return Screen(() => { });
            }

            public Task<AdShow> ShowRewardedAsync(string placement, string? adUnit, string customData, string userId, bool nonPersonalized)
            {
                lock (Rewarded)
                {
                    Rewarded.Add(new[] { placement, adUnit ?? "<none>", customData, userId });
                    Flags.Add(nonPersonalized);
                }
                return Task.FromResult(new AdShow { Kind = Fails ? AdShowKind.Failed : AdShowKind.Shown, Reason = Fails ? "no fill" : "" });
            }
        }

        sealed class FakeIdentity : IPlatformIdentityBridge
        {
            internal PlatformIdentityProof? Proof;
            internal int Asked;
            /// <summary>When set, the answer waits here.</summary>
            internal Hold? Hold;

            public async Task<PlatformIdentityProof?> GetProofAsync(CancellationToken cancel = default)
            {
                Interlocked.Increment(ref Asked);
                if (Hold != null) await Hold.StopAsync();
                return Proof;
            }
        }

        /// <summary>The server's side of the store: purchases by request id, what a proof answer does, the restore.</summary>
        sealed class Shop
        {
            internal readonly object Gate = new object();
            internal readonly Dictionary<string, JObject> Orders = new Dictionary<string, JObject>();
            internal int OrderSeq;
            /// <summary>An open purchase blocks a new request id (`purchase_in_progress`).</summary>
            internal bool OneOpen;
            internal Reply? StartRefusal;
            internal int LoseProofAnswers;
            internal bool WithholdReceipt;
            /// <summary>What the proof answer's `finish` carries; null leaves the field out.</summary>
            internal JToken? ProofFinish;
            /// <summary>What the restore row of a transaction carries as `finish`; a transaction not listed has no field.</summary>
            internal readonly Dictionary<string, JToken> RestoreFinish = new Dictionary<string, JToken>();
            internal Reply? ProofRefusal;
            internal string ProofStatus = "COMPLETED";
            /// <summary>The store the opened purchase names.</summary>
            internal string StoreName = "APP_STORE";
            /// <summary>The Google offer the opened purchase names (null for a one-time product).</summary>
            internal JObject? GoogleOffer;
            /// <summary>The Google subscription the opened purchase replaces (null for an ordinary purchase).</summary>
            internal JObject? GoogleReplace;
            internal JToken? ProofDuplicate;
            internal string SyncedTo = "";
            /// <summary>The next sync reads answer 503 this many times.</summary>
            internal int SyncFailures;
            /// <summary>The restore answers 503.</summary>
            internal bool RestoreFails;
            /// <summary>The proofs a minute the server reads for one player (0: no limit), those used in the current minute and the waits the client made for the next one.</summary>
            internal int RestoreLimit;
            internal int RestoreUsed;
            internal readonly List<long> RestoreWaits = new List<long>();
            /// <summary>The `duplicate` the proof answer carries beside the purchase.</summary>
            internal JToken? ProofDuplicateBody;
            /// <summary>What the restore answers per transaction id: result and the purchase it names.</summary>
            internal readonly Dictionary<string, (string Kind, string PurchaseId)> RestoreAnswers = new Dictionary<string, (string, string)>();
            /// <summary>The purchase each transaction was proven for; a restore of a known transaction names it.</summary>
            internal readonly Dictionary<string, string> TxnOrder = new Dictionary<string, string>();
            internal readonly List<int> RestoreSizes = new List<int>();
            internal int DuplicateRequests;
            internal readonly List<JObject> ProofBodies = new List<JObject>();

            internal JObject? ById(string id) => Orders.Values.FirstOrDefault(o => (string?)o["id"] == id);
        }

        /// <summary>The ads' server side.</summary>
        sealed class AdsShop
        {
            internal readonly object Gate = new object();
            /// <summary>Whether the server says an ad is due at a moment.</summary>
            internal bool MomentShow = true;
            /// <summary>What the claim and issue answers say about showing: false is a successful answer that withholds the right.</summary>
            internal bool MayShow = true;
            /// <summary>What a ticket read answers; the state is the wire value.</summary>
            internal string TicketState = "PAID";
            internal int TicketReads;
            internal readonly List<JObject> Moments = new List<JObject>();
            internal int LoseMomentAnswers;
            internal int FullscreenClaims;
            internal readonly List<string> FullscreenRequestIds = new List<string>();
            internal readonly List<JObject> FullscreenBodies = new List<JObject>();
            /// <summary>Claims whose answer is lost after the server took them, and a code the server refuses with.</summary>
            internal int LoseFullscreenAnswers;
            internal string FullscreenRefusal = "";
            /// <summary>The bodies of the fixed-reward asks, and of the boost claims (with the ticket each named).</summary>
            internal readonly List<JObject> RewardedAsks = new List<JObject>();
            internal readonly List<(string TicketId, JObject Body)> BoostClaims = new List<(string, JObject)>();
            internal int LoseRewardedAnswers;
            /// <summary>A code the server refuses an ask or a claim with, and the status it comes with.</summary>
            internal string RewardedRefusal = "";
            internal int RewardedRefusalStatus = 409;
            /// <summary>The ad unit a ticket names; null leaves it out (the bridge then uses its own).</summary>
            internal string? TicketAdUnit = "ca-app-pub-1/ticket-unit";
            internal readonly List<(string TicketId, JObject Body)> Outcomes = new List<(string, JObject)>();
            /// <summary>The outcome report is refused.</summary>
            internal bool OutcomeFails;
            internal int StatusReads;
            /// <summary>Placements added to the status answer after the four of the older tests (app-open, banner, another network).</summary>
            internal readonly List<JObject> ExtraPlacements = new List<JObject>();
            /// <summary>What the next moment that shows says about its format and unit.</summary>
            internal string MomentFormat = "";
            internal readonly List<string> Capabilities = new List<string>();
            internal readonly List<JObject> BannerReports = new List<JObject>();
            /// <summary>Banner reports whose answer is lost after the server counted them.</summary>
            internal int LoseBannerAnswers;
            /// <summary>Banner reports the server answers with this status (0 = counts them).</summary>
            internal int BannerFailStatus;
            /// <summary>What the status read says the age rule allows.</summary>
            internal string AdMode = "STANDARD";
            /// <summary>The network the status read names on the four placements every test has.</summary>
            internal string Network = "ADMOB";
        }

        static Reply ApiError(int status, string code) => new Reply { Status = status, Json = new JObject { ["error"] = new JObject { ["code"] = code, ["message"] = "x" } } };

        static JObject OrderJson(string id, string requestId, string status, string token, string store = "APP_STORE", JObject? googleOffer = null, JObject? googleReplace = null) => new JObject
        {
            ["id"] = id, ["requestId"] = requestId, ["steamOrderId"] = "", ["status"] = status, ["product"] = "season-pass", ["name"] = "Season pass", ["currency"] = "USD",
            ["amountMinor"] = 499, ["currencyDecimals"] = 2, ["createdAt"] = Clock.IsoNow(), ["failure"] = null, ["supportUrl"] = null, ["granted"] = null,
            ["store"] = new JObject { ["store"] = store, ["productId"] = StoreProductId, ["accountToken"] = token, ["extras"] = googleOffer == null && googleReplace == null ? null : new JObject { ["offer"] = googleOffer, ["replace"] = googleReplace } }, ["duplicate"] = null,
        };

        static JObject InventoryJson() => new JObject
        {
            ["enabled"] = true, ["capacity"] = 3, ["slots"] = new JArray(), ["pending"] = new JArray(), ["wallets"] = new JArray(), ["owned"] = new JArray(),
            ["season"] = null, ["purchaseBan"] = false, ["serverTime"] = Clock.IsoNow(),
        };

        static PlatformIdentityProof GameCenter() => new PlatformIdentityProof
        {
            Provider = "GAME_CENTER",
            Key = "gameCenter",
            Proof = new JObject
            {
                ["playerIdKind"] = "GAME", ["playerId"] = "A:_abc", ["teamPlayerId"] = "T:xyz", ["bundleId"] = "com.test.buried",
                ["publicKeyUrl"] = "https://static.gc.apple.com/public-key/gc-prod-6.cer", ["signature"] = "c2ln", ["salt"] = "c2FsdA==", ["timestamp"] = 1_800_000_000_000L,
            },
        };

        static PlatformIdentityProof PlayGames(string code) => new PlatformIdentityProof { Provider = "PLAY_GAMES", Key = "playGames", Proof = new JObject { ["serverAuthCode"] = code } };

        sealed class Rig
        {
            internal readonly FakeServer Server = new FakeServer();
            internal readonly Log Log = new Log();
            internal readonly Shop Shop = new Shop();
            internal readonly AdsShop AdsShop = new AdsShop();
            internal readonly FakeStore Store;
            internal readonly FakeAds Ads = new FakeAds();
            internal readonly FakeIdentity Identity = new FakeIdentity();
            internal readonly List<JObject> Sessions = new List<JObject>();
            internal readonly MemoryStore Kv = new MemoryStore();
            internal readonly JObject Config = new JObject();
            internal readonly Action BumpConfig;
            /// <summary>The fake wall clock (Unix ms), moved by the purchase and ad waits.</summary>
            internal long Now = 1_800_000_000_000;

            internal Rig()
            {
                Store = new FakeStore(Log);
                Server.GuestRoutes();
                BumpConfig = Server.ConfigRoute(Config);
                Server.On("POST", "/v1/sessions", call =>
                {
                    lock (Sessions) Sessions.Add(call.Json!);
                    return new Reply
                    {
                        Status = 201,
                        Json = new JObject { ["session"] = new JObject { ["id"] = SessionId, ["startedAt"] = Clock.IsoNow() }, ["heartbeatSeconds"] = 60 },
                    };
                });
                Server.On("GET", "/v1/me/economy", _ => FakeServer.Ok(InventoryJson()));
                Server.On("POST", "/v1/me/economy/purchases", Start);
                Server.On("GET", "/v1/me/economy/purchases", _ =>
                {
                    lock (Shop.Gate) return FakeServer.Ok(new JObject { ["purchases"] = new JArray(Shop.Orders.Values.Select(o => o.DeepClone())), ["serverTime"] = Clock.IsoNow() });
                });
                Server.On("POST", "/v1/me/economy/store/restore", Restore);
                Server.OnPrefix("GET", "/v1/me/economy/purchases/", call =>
                {
                    lock (Shop.Gate)
                    {
                        var order = Shop.ById(call.Path.Substring("/v1/me/economy/purchases/".Length));
                        return order != null ? FakeServer.Ok(new JObject { ["purchase"] = order.DeepClone() }) : ApiError(404, "purchase_not_found");
                    }
                });
                Server.OnPrefix("POST", "/v1/me/economy/purchases/", Act);
                RouteAds();
            }

            Reply Start(FakeCall call)
            {
                lock (Shop.Gate)
                {
                    var requestId = (string)call.Json!["requestId"]!;
                    Log.Add("start");
                    if (Shop.StartRefusal != null) return Shop.StartRefusal;
                    if (Shop.Orders.TryGetValue(requestId, out var known)) return FakeServer.Ok(new JObject { ["purchase"] = known.DeepClone() });
                    if (Shop.OneOpen)
                    {
                        var open = Shop.Orders.Values.FirstOrDefault(o => (string?)o["status"] == "AWAITING_STORE");
                        if (open != null)
                        {
                            var refusal = ApiError(409, "purchase_in_progress");
                            ((JObject)refusal.Json!)["purchaseId"] = open["id"];
                            return refusal;
                        }
                    }
                    var number = (++Shop.OrderSeq).ToString();
                    var order = OrderJson($"ord_{new string('a', 20 - number.Length)}{number}", requestId, "AWAITING_STORE", $"00000000-0000-4000-8000-00000000000{number}", Shop.StoreName, Shop.GoogleOffer, Shop.GoogleReplace);
                    Shop.Orders[requestId] = order;
                    return new Reply { Status = 201, Json = new JObject { ["purchase"] = order.DeepClone() } };
                }
            }

            Reply Restore(FakeCall call)
            {
                lock (Shop.Gate)
                {
                    if (Shop.RestoreFails) return ApiError(503, "unavailable");
                    var proofs = (JArray)call.Json!["proofs"]!;
                    if (Shop.RestoreLimit > 0)
                    {
                        if (Shop.RestoreUsed + proofs.Count > Shop.RestoreLimit)
                        {
                            var limited = ApiError(429, "too_many_store_reads");
                            ((JObject)limited.Json!).Add("retryAfter", 60);
                            return limited;
                        }
                        Shop.RestoreUsed += proofs.Count;
                    }
                    Shop.RestoreSizes.Add(proofs.Count);
                    var results = new JArray();
                    var index = 0;
                    foreach (var p in proofs.OfType<JObject>())
                    {
                        var txn = (string?)p["signedTransaction"] ?? "";
                        var known = Shop.RestoreAnswers.TryGetValue(txn, out var answer);
                        var entry = new JObject { ["index"] = index, ["result"] = known ? answer.Kind : "ALREADY" };
                        if (known && answer.PurchaseId.Length > 0) entry["purchaseId"] = answer.PurchaseId;
                        else if (!known && Shop.TxnOrder.TryGetValue(txn, out var proven)) entry["purchaseId"] = proven;
                        if (Shop.RestoreFinish.TryGetValue(txn, out var finish)) entry["finish"] = finish.DeepClone();
                        results.Add(entry);
                        index++;
                    }
                    return FakeServer.Ok(new JObject { ["results"] = results });
                }
            }

            Reply Act(FakeCall call)
            {
                lock (Shop.Gate)
                {
                    var rest = call.Path.Substring("/v1/me/economy/purchases/".Length);
                    var id = rest.Substring(0, rest.IndexOf('/'));
                    var action = rest.Substring(rest.IndexOf('/') + 1);
                    var order = Shop.ById(id);
                    if (order == null) return ApiError(404, "purchase_not_found");
                    switch (action)
                    {
                        case "proof":
                        {
                            var proof = (JObject)call.Json!["proof"]!;
                            var txn = (string?)proof["signedTransaction"] ?? (string?)proof["purchaseToken"] ?? "";
                            Log.Add($"proof:{txn}");
                            Shop.ProofBodies.Add(call.Json!);
                            Shop.TxnOrder[txn] = id;
                            if (Shop.ProofRefusal != null) return Shop.ProofRefusal;
                            order["status"] = Shop.ProofStatus;
                            if (Shop.ProofDuplicate != null) order["duplicate"] = Shop.ProofDuplicate.DeepClone();
                            var body = new JObject { ["purchase"] = order.DeepClone() };
                            if (!Shop.WithholdReceipt && Shop.ProofStatus == "COMPLETED") body["receipt"] = new JObject { ["grantId"] = $"gr_{id}" };
                            if (Shop.ProofFinish != null) body["finish"] = Shop.ProofFinish.DeepClone();
                            if (Shop.ProofDuplicateBody != null) body["duplicate"] = Shop.ProofDuplicateBody.DeepClone();
                            if (Shop.LoseProofAnswers > 0)
                            {
                                Shop.LoseProofAnswers--;
                                throw new KrtuworksException("network_error", "No answer: the connection dropped");
                            }
                            return FakeServer.Ok(body);
                        }
                        case "sync":
                            Log.Add("sync");
                            if (Shop.SyncFailures > 0)
                            {
                                Shop.SyncFailures--;
                                return ApiError(503, "unavailable");
                            }
                            if (Shop.SyncedTo.Length > 0) order["status"] = Shop.SyncedTo;
                            return FakeServer.Ok(new JObject { ["purchase"] = order.DeepClone() });
                        case "duplicate/requested":
                            Shop.DuplicateRequests++;
                            return FakeServer.Ok(new JObject { ["purchase"] = order.DeepClone() });
                        default:
                            return ApiError(404, "not_found");
                    }
                }
            }

            JObject TicketJson(string placement, string kind) => new JObject
            {
                ["ticketId"] = TicketId, ["placement"] = placement, ["kind"] = kind, ["state"] = "CLAIMED", ["customData"] = TicketId, ["userId"] = "0123456789abcdef0123456789abcdef",
                ["ref"] = "match:m1:seat:2", ["adUnit"] = AdsShop.TicketAdUnit, ["startBy"] = "2030-01-01T00:00:00Z", ["reward"] = new JObject { ["currency"] = "coin", ["amount"] = 50 },
            };

            void RouteAds()
            {
                Server.On("GET", "/v1/me/ads", _ =>
                {
                    lock (AdsShop.Gate) AdsShop.StatusReads++;
                    lock (AdsShop.Gate) AdsShop.Capabilities.Add(_.Query.TryGetValue("capabilities", out var report) ? report : "<none>");
                    var network = AdsShop.Network;
                    var shownPlacements = new JArray
                    {
                        new JObject { ["placement"] = "level-complete", ["type"] = "FULLSCREEN", ["network"] = network, ["available"] = true },
                        new JObject { ["placement"] = "extra-life", ["type"] = "REWARDED", ["network"] = network, ["available"] = true, ["rewardKind"] = "FIXED", ["reward"] = new JObject { ["currency"] = "coin", ["amount"] = 50 }, ["remainingToday"] = 2 },
                        new JObject { ["placement"] = "crate", ["type"] = "REWARDED", ["network"] = network, ["available"] = false, ["rewardKind"] = "FIXED", ["reward"] = new JObject { ["item"] = "key", ["qty"] = 1 } },
                        new JObject { ["placement"] = "double", ["type"] = "REWARDED", ["network"] = network, ["available"] = true, ["rewardKind"] = "BOOST" },
                    };
                    lock (AdsShop.Gate) foreach (var extra in AdsShop.ExtraPlacements) shownPlacements.Add(extra);
                    return FakeServer.Ok(new JObject
                    {
                        ["enabled"] = true, ["platformEligible"] = true, ["adMode"] = AdsShop.AdMode, ["exempt"] = new JObject { ["adFree"] = false, ["seasonPass"] = true },
                        ["placements"] = shownPlacements,
                        ["offers"] = new JArray { new JObject { ["ticketId"] = TicketId, ["ref"] = "match:m1:seat:2", ["placement"] = "double", ["kind"] = "BOOST", ["reward"] = new JObject { ["currency"] = "coin", ["amount"] = 20 }, ["startBy"] = "2030-01-01T00:00:00Z" } },
                        ["serverTime"] = Clock.IsoNow(),
                    });
                });
                Server.On("POST", "/v1/me/ads/moments", call =>
                {
                    lock (AdsShop.Gate)
                    {
                        AdsShop.Moments.Add(call.Json!);
                        if (AdsShop.LoseMomentAnswers > 0)
                        {
                            AdsShop.LoseMomentAnswers--;
                            throw new KrtuworksException("network_error", "No answer: the connection dropped");
                        }
                        if (!AdsShop.MomentShow) return FakeServer.Ok(new JObject { ["show"] = false });
                        var shows = new JObject { ["show"] = true, ["showId"] = "00000000-0000-4000-8000-000000000001" };
                        if (AdsShop.MomentFormat.Length > 0) { shows["network"] = "ADMOB"; shows["format"] = AdsShop.MomentFormat; shows["unit"] = "ca-app-pub-1/from-server"; }
                        return FakeServer.Ok(shows);
                    }
                });
                Server.On("POST", "/v1/me/ads/banner/impressions", call =>
                {
                    lock (AdsShop.Gate)
                    {
                        AdsShop.BannerReports.Add(call.Json!);
                        if (AdsShop.LoseBannerAnswers > 0)
                        {
                            AdsShop.LoseBannerAnswers--;
                            throw new KrtuworksException("network_error", "No answer: the connection dropped");
                        }
                        if (AdsShop.BannerFailStatus > 0) return ApiError(AdsShop.BannerFailStatus, "banner_report_refused");
                    }
                    return FakeServer.Ok(new JObject { ["counted"] = (int)(long)call.Json!["count"]! });
                });
                Server.OnPrefix("POST", "/v1/me/ads/fullscreen/", call =>
                {
                    lock (AdsShop.Gate)
                    {
                        if (AdsShop.FullscreenRefusal.Length > 0) return ApiError(409, AdsShop.FullscreenRefusal);
                        AdsShop.FullscreenClaims++;
                        AdsShop.FullscreenBodies.Add(call.Json!);
                        AdsShop.FullscreenRequestIds.Add((string)call.Json!["requestId"]!);
                        if (AdsShop.LoseFullscreenAnswers > 0)
                        {
                            AdsShop.LoseFullscreenAnswers--;
                            throw new KrtuworksException("network_error", "No answer: the connection dropped");
                        }
                        return FakeServer.Ok(new JObject { ["state"] = "SHOWN", ["replayed"] = AdsShop.FullscreenClaims > 1, ["mayShow"] = AdsShop.MayShow });
                    }
                });
                Server.On("POST", "/v1/me/ads/rewarded", call =>
                {
                    lock (AdsShop.Gate)
                    {
                        AdsShop.RewardedAsks.Add(call.Json!);
                        if (AdsShop.RewardedRefusal.Length > 0) return ApiError(AdsShop.RewardedRefusalStatus, AdsShop.RewardedRefusal);
                        if (AdsShop.LoseRewardedAnswers > 0)
                        {
                            AdsShop.LoseRewardedAnswers--;
                            throw new KrtuworksException("network_error", "No answer: the connection dropped");
                        }
                        // the same request id is the same ticket
                        var replayed = AdsShop.RewardedAsks.Count(b => (string?)b["requestId"] == (string?)call.Json!["requestId"]) > 1;
                        return FakeServer.Ok(new JObject { ["ticket"] = TicketJson((string)call.Json!["placement"]!, "FIXED"), ["replayed"] = replayed, ["mayShow"] = AdsShop.MayShow });
                    }
                });
                Server.OnPrefix("GET", "/v1/me/ads/rewarded/", call =>
                {
                    lock (AdsShop.Gate)
                    {
                        AdsShop.TicketReads++;
                        var id = call.Path.Substring("/v1/me/ads/rewarded/".Length);
                        if (id != TicketId) return ApiError(404, "ticket_not_found");
                        var ticket = TicketJson("double", "BOOST");
                        ticket["state"] = AdsShop.TicketState;
                        ticket.Remove("customData");
                        ticket.Remove("userId");
                        ticket.Remove("adUnit");
                        if (AdsShop.TicketState == "PAID") ticket["paidAt"] = "2030-01-01T00:00:10Z";
                        return FakeServer.Ok(new JObject { ["ticket"] = ticket });
                    }
                });
                Server.OnPrefix("POST", "/v1/me/ads/rewarded/", call =>
                {
                    lock (AdsShop.Gate)
                    {
                        var rest = call.Path.Substring("/v1/me/ads/rewarded/".Length);
                        var ticketId = rest.Substring(0, rest.IndexOf('/'));
                        if (rest.EndsWith("/outcome"))
                        {
                            AdsShop.Outcomes.Add((ticketId, call.Json!));
                            return AdsShop.OutcomeFails ? ApiError(500, "outcome_failed") : FakeServer.Ok(new JObject());
                        }
                        AdsShop.BoostClaims.Add((ticketId, call.Json!));
                        if (AdsShop.RewardedRefusal.Length > 0) return ApiError(AdsShop.RewardedRefusalStatus, AdsShop.RewardedRefusal);
                        if (AdsShop.LoseRewardedAnswers > 0)
                        {
                            AdsShop.LoseRewardedAnswers--;
                            throw new KrtuworksException("network_error", "No answer: the connection dropped");
                        }
                        return FakeServer.Ok(new JObject { ["ticket"] = TicketJson("double", "BOOST"), ["replayed"] = AdsShop.BoostClaims.Count > 1, ["mayShow"] = AdsShop.MayShow });
                    }
                });
            }

            internal bool RestoreNeverLifts;

            /// <summary>The purchase and ad waits move the fake clock and return at once; every other wait (the client's one-second loop) is real.</summary>
            internal async Task Delay(TimeSpan wait, CancellationToken stop)
            {
                var ms = (long)wait.TotalMilliseconds;
                if (ms == 60_000)
                {
                    // the server's minute passes (or, for the test that says so, does not lift the limit)
                    Interlocked.Add(ref Now, ms);
                    if (!RestoreNeverLifts) Shop.RestoreUsed = 0;
                    Shop.RestoreWaits.Add(ms);
                    await Task.Yield();
                    return;
                }
                if (ms == 500 || ms == 1500 || ms == 2000)
                {
                    Interlocked.Add(ref Now, ms);
                    await Task.Yield();
                    return;
                }
                await Task.Delay(wait, stop);
            }

            internal async Task<KrtuworksClient> Launch(string platform = "IOS", bool withStore = true, bool withAds = true, bool autoSignIn = false, IAdsBridge[]? ads = null)
            {
                var krtu = await Start(platform, withStore, withAds, autoSignIn, ads);
                if (krtu.Player == null) await krtu.SignInAsGuestAsync("2000-01-01", Terms);
                await krtu.ReadyAsync();
                await krtu.Economy.Recovery;
                return krtu;
            }

            /// <summary>The client of a launch, its settle under way.</summary>
            internal async Task<KrtuworksClient> Start(string platform = "IOS", bool withStore = true, bool withAds = true, bool autoSignIn = false, IAdsBridge[]? ads = null)
            {
                var krtu = await KrtuworksClient.InitializeAsync(Server.Options(Kv, null, o =>
                {
                    o.Platform = platform;
                    o.Sessions = true;
                    if (withStore) o.StoreBridge = Store;
                    if (withAds) o.AdsBridges = ads ?? new IAdsBridge[] { Ads };
                    o.IdentityBridge = Identity;
                    o.AutoPlatformSignIn = autoSignIn;
                    o.Delay = Delay;
                    o.WallClockMs = () => Interlocked.Read(ref Now);
                }));
                await krtu.RefreshConfigAsync();
                return krtu;
            }

            internal async Task<JObject> Records() => JObject.Parse(await Kv.GetAsync($"krtu:buried.test.native:store:pending:{Guest}") ?? "{}");

            /// <summary>Two open purchases of one product, the second order's transaction listed first.</summary>
            internal async Task TwoLeftBehind()
            {
                var first = Store.MakeProof(StoreProductId);
                var second = Store.MakeProof(StoreProductId);
                Store.Open.Add(first);
                Store.Open.Add(second);
                lock (Shop.Gate)
                {
                    Shop.Orders["req-a"] = OrderJson("ord_aaaaaaaaaaaaaaaaaaaa", "req-a", "AWAITING_STORE", "00000000-0000-4000-8000-00000000000a");
                    Shop.Orders["req-b"] = OrderJson("ord_bbbbbbbbbbbbbbbbbbbb", "req-b", "AWAITING_STORE", "00000000-0000-4000-8000-00000000000b");
                }
                var started = Interlocked.Read(ref Now);
                var record = new JObject
                {
                    ["req-a"] = new JObject { ["productKey"] = "season-pass", ["offerId"] = Offer, ["startedAt"] = started, ["purchaseId"] = "ord_aaaaaaaaaaaaaaaaaaaa", ["storeProductId"] = StoreProductId },
                    ["req-b"] = new JObject { ["productKey"] = "season-pass", ["offerId"] = Offer, ["startedAt"] = started + 1, ["purchaseId"] = "ord_bbbbbbbbbbbbbbbbbbbb", ["storeProductId"] = StoreProductId },
                };
                await Kv.SetAsync($"krtu:buried.test.native:store:pending:{Guest}", record.ToString());
            }

            /// <summary>A device that died after paying: the record and the order the first launch left, and the transaction the store still shows unfinished.</summary>
            internal async Task<StoreProof> LeftBehind(bool withRecord)
            {
                var proof = Store.MakeProof(StoreProductId);
                Store.Open.Add(proof);
                lock (Shop.Gate) Shop.Orders["req-left"] = OrderJson("ord_aaaaaaaaaaaaaaaaaaaa", "req-left", "AWAITING_STORE", "00000000-0000-4000-8000-000000000009");
                if (withRecord)
                {
                    var record = new JObject
                    {
                        ["req-left"] = new JObject
                        {
                            ["productKey"] = "season-pass", ["offerId"] = Offer, ["startedAt"] = Interlocked.Read(ref Now), ["purchaseId"] = "ord_aaaaaaaaaaaaaaaaaaaa", ["storeProductId"] = StoreProductId,
                        },
                    };
                    await Kv.SetAsync($"krtu:buried.test.native:store:pending:{Guest}", record.ToString());
                }
                return proof;
            }

            /// <summary>The token route knows the platform-identity grant: <paramref name="linked"/> decides whether a Krtuworks ID is linked to the proof.</summary>
            internal List<FakeCall> RoutePlatformGrant(bool linked, string error = "platform_identity_not_linked")
            {
                var seen = new List<FakeCall>();
                Server.On("POST", "/oidc/token", call =>
                {
                    if (call.Field("grant_type") == PlatformGrant)
                    {
                        lock (seen) seen.Add(call);
                        return linked ? FakeServer.Ok(FakeServer.TokenAnswer("pw_linked_bbbbbbbbbbbb", new JObject { ["preferred_username"] = "tuna" })) : FakeServer.OAuthError("invalid_grant", error);
                    }
                    return FakeServer.Ok(FakeServer.TokenAnswer("pw_linked_bbbbbbbbbbbb"));
                });
                return seen;
            }

            internal void GiveGameCenterProof()
            {
                Identity.Proof = GameCenter();
            }
        }

        static Task<KrtuworksException> Refused(Func<Task> code) => AsyncAssert.ThrowsAsync<KrtuworksException>(code);

        // ── Store ─────────────────────────────────────────────────────────────

        [Test]
        public async Task APurchaseIsFinishedOnlyAfterTheServersReceipt()
        {
            var rig = new Rig();
            var krtu = await rig.Launch();
            var result = await krtu.Economy.PurchaseAsync("season-pass", Offer);
            Assert.That(result.Outcome, Is.EqualTo("COMPLETED"));
            Assert.That(rig.Log.All(), Is.EqualTo(new[] { "start", "bridge.purchase", "proof:tx1", "finish:tx1:gr_ord_aaaaaaaaaaaaaaaaaaa1" }));
            // the store was asked for the product the server named with the server's per-order token
            Assert.That(rig.Store.Asked[0], Is.EqualTo((StoreProductId, "00000000-0000-4000-8000-000000000001")));
            Assert.That(rig.Store.Unfinished, Is.EqualTo(0));
            // the proof went in the App Store's shape, with the open session
            var sent = rig.Shop.ProofBodies[0];
            Assert.That((string?)sent["sessionId"], Is.EqualTo(SessionId));
            Assert.That((string?)sent["proof"]!["store"], Is.EqualTo("APP_STORE"));
            Assert.That((string?)sent["proof"]!["signedTransaction"], Is.EqualTo("tx1"));
            // nothing is left on the device, and the inventory was read again
            Assert.That((await rig.Records()).Count, Is.EqualTo(0));
            Assert.That(rig.Server.Count("GET", "/v1/me/economy"), Is.GreaterThanOrEqualTo(1));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AGooglePurchaseSendsTheTokenAndTheProduct()
        {
            var rig = new Rig();
            rig.Store.AppFinishes = false;
            rig.Store.Script.Add(new StorePurchase { Kind = StorePurchaseKind.Purchased, Proof = new StoreProof { Store = "GOOGLE_PLAY", TransactionId = "GPA.1", ProductId = StoreProductId, Wire = new JObject { ["store"] = "GOOGLE_PLAY", ["productId"] = StoreProductId, ["purchaseToken"] = "token-1" } } });
            var krtu = await rig.Launch("ANDROID");
            Assert.That((await krtu.Economy.PurchaseAsync("season-pass", Offer)).Outcome, Is.EqualTo("COMPLETED"));
            var proof = rig.Shop.ProofBodies[0]["proof"]!;
            Assert.That((string?)proof["store"], Is.EqualTo("GOOGLE_PLAY"));
            Assert.That((string?)proof["productId"], Is.EqualTo(StoreProductId));
            Assert.That((string?)proof["purchaseToken"], Is.EqualTo("token-1"));
            Assert.That(proof["signedTransaction"], Is.Null);
            Assert.That(rig.Log.Count("finish:GPA.1"), Is.EqualTo(1), "a receipt finishes the transaction in any store");
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ALostProofAnswerIsSentAgainAndFinishedOnce()
        {
            var rig = new Rig();
            rig.Shop.LoseProofAnswers = 1;
            var krtu = await rig.Launch();
            Assert.That((await krtu.Economy.PurchaseAsync("season-pass", Offer)).Outcome, Is.EqualTo("COMPLETED"));
            Assert.That(rig.Log.Count("proof:tx1"), Is.EqualTo(2));
            Assert.That(rig.Log.Count("finish:"), Is.EqualTo(1));
            Assert.That(rig.Log.At("finish:"), Is.GreaterThan(rig.Log.At("proof:tx1")));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task WithNoAnswerAtAll_NothingIsFinishedAndTheNextLaunchSettlesIt()
        {
            var rig = new Rig();
            rig.Shop.LoseProofAnswers = 3;
            var first = await rig.Launch();
            var result = await first.Economy.PurchaseAsync("season-pass", Offer);
            Assert.That(result.Outcome, Is.EqualTo("PENDING"));
            Assert.That(rig.Log.Count("proof:tx1"), Is.EqualTo(3));
            Assert.That(rig.Log.Count("finish:"), Is.EqualTo(0));
            Assert.That(rig.Store.Unfinished, Is.EqualTo(1));
            Assert.That((await rig.Records()).Count, Is.EqualTo(1));
            await first.ShutdownAsync();
            // the next launch finds the transaction unfinished in the store and the purchase in the record: the server answers the receipt
            var again = await rig.Launch();
            Assert.That(rig.Log.Count("proof:tx1"), Is.EqualTo(4));
            Assert.That(rig.Log.Count("finish:tx1:"), Is.EqualTo(1));
            Assert.That(rig.Store.Unfinished, Is.EqualTo(0));
            Assert.That((await rig.Records()).Count, Is.EqualTo(0));
            await again.ShutdownAsync();
        }

        [Test]
        public async Task AnAnswerWithoutAReceiptFinishesNothing()
        {
            var rig = new Rig();
            rig.Shop.WithholdReceipt = true;
            var first = await rig.Launch();
            var result = await first.Economy.PurchaseAsync("season-pass", Offer);
            Assert.That(result.Outcome, Is.EqualTo("COMPLETED"));
            Assert.That(rig.Log.Count("proof:tx1"), Is.EqualTo(1));
            Assert.That(rig.Log.Count("finish:"), Is.EqualTo(0));
            Assert.That(rig.Store.Unfinished, Is.EqualTo(1));
            // the record stays: the next launch sends the transaction again
            Assert.That((await rig.Records()).Count, Is.EqualTo(1));
            await first.ShutdownAsync();
            rig.Shop.WithholdReceipt = false;
            var again = await rig.Launch();
            Assert.That(rig.Log.Count("finish:tx1:"), Is.EqualTo(1));
            Assert.That(rig.Store.Unfinished, Is.EqualTo(0));
            Assert.That((await rig.Records()).Count, Is.EqualTo(0));
            await again.ShutdownAsync();
        }

        [Test]
        public async Task ARestoreRowThatSaysFinishFinishesTheTransactionWithoutAGrant()
        {
            var rig = new Rig();
            var proof = await rig.LeftBehind(false);
            rig.Shop.RestoreAnswers[proof.TransactionId] = ("REVIEW", "");
            rig.Shop.RestoreFinish[proof.TransactionId] = true;
            var krtu = await rig.Launch();
            Assert.That(rig.Log.Count("proof:"), Is.EqualTo(0));
            Assert.That(rig.Log.Count("finish:tx1:"), Is.EqualTo(1));
            Assert.That(rig.Store.Unfinished, Is.EqualTo(0));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ARestoreRowThatSaysFalseOrNothingUsefulFinishesNothing()
        {
            foreach (var value in new JToken[] { false, "true", 1, JValue.CreateNull() })
            {
                var rig = new Rig();
                var proof = await rig.LeftBehind(false);
                rig.Shop.RestoreAnswers[proof.TransactionId] = ("REVIEW", "");
                rig.Shop.RestoreFinish[proof.TransactionId] = value;
                var krtu = await rig.Launch();
                Assert.That(rig.Log.Count("finish:"), Is.EqualTo(0), value.ToString());
                Assert.That(rig.Store.Unfinished, Is.EqualTo(1), value.ToString());
                await krtu.ShutdownAsync();
            }
        }

        [Test]
        public async Task ATransactionOfAStoreTheServerFinishesIsNeverFinishedOnTheServersSaySo()
        {
            var rig = new Rig();
            rig.Store.AppFinishes = false;
            var google = new StoreProof { Store = "GOOGLE_PLAY", TransactionId = "GPA.9", ProductId = StoreProductId, Wire = new JObject { ["store"] = "GOOGLE_PLAY", ["productId"] = StoreProductId, ["purchaseToken"] = "token-9" } };
            rig.Store.Open.Add(google);
            rig.Shop.RestoreAnswers[""] = ("REVIEW", "");
            rig.Shop.RestoreFinish[""] = true;
            var krtu = await rig.Launch("ANDROID");
            Assert.That(rig.Log.Count("finish:"), Is.EqualTo(0));
            Assert.That(rig.Store.Unfinished, Is.EqualTo(1));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AProofAnswerThatSaysFinishFinishesWithoutAReceipt()
        {
            var rig = new Rig();
            rig.Shop.WithholdReceipt = true;
            rig.Shop.ProofFinish = true;
            var krtu = await rig.Launch();
            await krtu.Economy.PurchaseAsync("season-pass", Offer);
            Assert.That(rig.Log.Count("finish:tx1:"), Is.EqualTo(1));
            Assert.That(rig.Store.Unfinished, Is.EqualTo(0));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AProofAnswerThatSaysFinishFalseAndHasNoReceiptFinishesNothing()
        {
            var rig = new Rig();
            rig.Shop.WithholdReceipt = true;
            rig.Shop.ProofFinish = false;
            var krtu = await rig.Launch();
            await krtu.Economy.PurchaseAsync("season-pass", Offer);
            Assert.That(rig.Log.Count("finish:"), Is.EqualTo(0));
            Assert.That(rig.Store.Unfinished, Is.EqualTo(1));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AServerRefusalOfTheProofLeavesTheTransactionUnfinishedAndTheRecord()
        {
            var rig = new Rig();
            rig.Shop.ProofRefusal = ApiError(422, "proof_invalid");
            var first = await rig.Launch();
            var err = await Refused(() => first.Economy.PurchaseAsync("season-pass", Offer));
            Assert.That(err.Code, Is.EqualTo("proof_invalid"));
            Assert.That(rig.Log.Count("finish:"), Is.EqualTo(0));
            Assert.That(rig.Store.Unfinished, Is.EqualTo(1));
            Assert.That((await rig.Records()).Count, Is.EqualTo(1));
            await first.ShutdownAsync();
            // control: the server accepting, the next launch finishes the same transaction (the refusal, not the flow, held it back)
            rig.Shop.ProofRefusal = null;
            var again = await rig.Launch();
            Assert.That(rig.Log.Count("finish:tx1:"), Is.EqualTo(1));
            await again.ShutdownAsync();
        }

        [TestCase(503, "unavailable")]
        [TestCase(500, "internal_error")]
        [TestCase(429, "rate_limited")]
        [TestCase(502, "")]
        [TestCase(200, "no_purchase")]
        public async Task AnAnswerThatDoesNotSettleAPaidPurchaseIsPending_TheNextLaunchSettlesIt(int status, string code)
        {
            var rig = new Rig();
            rig.Shop.ProofRefusal = code == "no_purchase" ? new Reply { Status = 200, Json = new JObject() }
                : status == 502 ? new Reply { Status = 502, Body = System.Text.Encoding.UTF8.GetBytes("<html>Bad gateway</html>"), Headers = { ["content-type"] = "text/html" } }
                : ApiError(status, code);
            var first = await rig.Launch();
            var result = await first.Economy.PurchaseAsync("season-pass", Offer);
            Assert.That(result.Outcome, Is.EqualTo("PENDING"), "the store has charged: not a failure");
            Assert.That(rig.Log.Count("finish:"), Is.EqualTo(0));
            Assert.That(rig.Store.Unfinished, Is.EqualTo(1));
            Assert.That((await rig.Records()).Count, Is.EqualTo(1));
            await first.ShutdownAsync();
            rig.Shop.ProofRefusal = null;
            var again = await rig.Launch();
            Assert.That(rig.Log.Count("finish:tx1:"), Is.EqualTo(1), "the next launch finishes the same transaction");
            Assert.That((await rig.Records()).Count, Is.EqualTo(0));
            await again.ShutdownAsync();
        }

        [Test]
        public async Task AServerRefusalWithItsOwnCodeIsStillAnError_ControlOfThePendingCases()
        {
            var rig = new Rig();
            rig.Shop.ProofRefusal = ApiError(409, "proof_mismatch");
            var first = await rig.Launch();
            Assert.That((await Refused(() => first.Economy.PurchaseAsync("season-pass", Offer))).Code, Is.EqualTo("proof_mismatch"));
            await first.ShutdownAsync();
        }

        [Test]
        public async Task AFinishThatFailsInTheStoreIsSentAgainAtTheNextLaunch()
        {
            var rig = new Rig();
            rig.Store.ThrowOnFinish = true;
            var first = await rig.Launch();
            Assert.That((await first.Economy.PurchaseAsync("season-pass", Offer)).Outcome, Is.EqualTo("COMPLETED"));
            Assert.That(rig.Log.Count("finish:"), Is.EqualTo(1));
            Assert.That(rig.Store.Unfinished, Is.EqualTo(1));
            await first.ShutdownAsync();
            rig.Store.ThrowOnFinish = false;
            var again = await rig.Launch();
            Assert.That(rig.Log.Count("finish:"), Is.EqualTo(2));
            Assert.That(rig.Store.Unfinished, Is.EqualTo(0));
            await again.ShutdownAsync();
        }

        [Test]
        public async Task APendingStoreWaits_AndAnApprovedPurchaseIsFinishedOnSync()
        {
            var rig = new Rig();
            rig.Store.Script.Add(new StorePurchase { Kind = StorePurchaseKind.Pending });
            var krtu = await rig.Launch();
            var result = await krtu.Economy.PurchaseAsync("season-pass", Offer);
            Assert.That(result.Outcome, Is.EqualTo("AWAITING_APPROVAL"));
            Assert.That(rig.Log.Count("proof:"), Is.EqualTo(0));
            Assert.That(rig.Log.Count("finish:"), Is.EqualTo(0));
            // the approval arrives: the store lists the transaction and the server has settled the purchase
            rig.Store.Open.Add(rig.Store.MakeProof(StoreProductId));
            rig.Shop.SyncedTo = "COMPLETED";
            var synced = await krtu.Economy.SyncPurchaseAsync(result.Purchase!.Id);
            Assert.That(synced.Status, Is.EqualTo("COMPLETED"));
            Assert.That(rig.Log.Count("proof:tx1"), Is.EqualTo(1));
            Assert.That(rig.Log.Count("finish:tx1:"), Is.EqualTo(1));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task CancellingInTheStoreSendsNothing_AndTheNextTryGoesOnWithTheOpenPurchase()
        {
            var rig = new Rig { Shop = { OneOpen = true } };
            rig.Store.Script.Add(new StorePurchase { Kind = StorePurchaseKind.Cancelled });
            var krtu = await rig.Launch();
            var first = await krtu.Economy.PurchaseAsync("season-pass", Offer);
            Assert.That(first.Outcome, Is.EqualTo("CANCELED"));
            Assert.That(rig.Log.Count("proof:"), Is.EqualTo(0));
            Assert.That(rig.Log.Count("sync"), Is.EqualTo(0));
            Assert.That(rig.Log.Count("start"), Is.EqualTo(1));
            Assert.That((await rig.Records()).Count, Is.EqualTo(0));
            // control: a second try (new request id) goes on with the purchase the server still holds open and completes
            var second = await krtu.Economy.PurchaseAsync("season-pass", Offer);
            Assert.That(second.Outcome, Is.EqualTo("COMPLETED"));
            Assert.That(second.Purchase!.Id, Is.EqualTo(first.Purchase!.Id));
            Assert.That(rig.Log.Count("finish:"), Is.EqualTo(1));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ARefusalTheBridgeNamesByCodeEndsThePurchaseWithThatCodeAndNothingIsKept()
        {
            var rig = new Rig();
            rig.Store.Script.Add(new StorePurchase { Kind = StorePurchaseKind.Failed, Reason = "This subscription was bought with another Google account on this device.", Code = "subscription_other_account" });
            var krtu = await rig.Launch();
            var refused = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => krtu.Economy.PurchaseAsync("season-pass", Offer));
            Assert.That(refused!.Code, Is.EqualTo("subscription_other_account"));
            Assert.That(refused.Message, Is.EqualTo("This subscription was bought with another Google account on this device."));
            Assert.That(rig.Log.Count("proof:"), Is.EqualTo(0));
            Assert.That((await rig.Records()).Count, Is.EqualTo(0), "the checkout record is gone: nothing was paid");
            // control: the next purchase of the player is not blocked by the refusal
            rig.Store.Script.Add(new StorePurchase { Kind = StorePurchaseKind.Failed, Reason = "billing unavailable" });
            Assert.That((await krtu.Economy.PurchaseAsync("season-pass", Offer)).Outcome, Is.EqualTo("FAILED"), "a failure without a code stays a failed result");
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AFailedStoreSendsNothing()
        {
            var rig = new Rig();
            rig.Store.Script.Add(new StorePurchase { Kind = StorePurchaseKind.Failed, Reason = "billing unavailable" });
            var krtu = await rig.Launch();
            Assert.That((await krtu.Economy.PurchaseAsync("season-pass", Offer)).Outcome, Is.EqualTo("FAILED"));
            Assert.That(rig.Log.Count("proof:"), Is.EqualTo(0));
            Assert.That((await rig.Records()).Count, Is.EqualTo(0));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ABridgeThatThrowsIsAFailedStore()
        {
            var rig = new Rig();
            var throwing = new ThrowingStore();
            var krtu = await KrtuworksClient.InitializeAsync(rig.Server.Options(rig.Kv, null, o =>
            {
                o.Platform = "IOS";
                o.Sessions = true;
                o.StoreBridge = throwing;
                o.AutoPlatformSignIn = false;
            }));
            await krtu.RefreshConfigAsync();
            await krtu.SignInAsGuestAsync("2000-01-01", Terms);
            await krtu.ReadyAsync();
            Assert.That((await krtu.Economy.PurchaseAsync("season-pass", Offer)).Outcome, Is.EqualTo("FAILED"));
            Assert.That(rig.Log.Count("proof:"), Is.EqualTo(0));
            await krtu.ShutdownAsync();
        }

        sealed class ThrowingStore : IMobileStoreBridge
        {
            public bool AppFinishes => true;
            public Task<string> StorefrontAsync() => Task.FromResult("");
            public Task<IReadOnlyList<StoreProduct>> ListProductsAsync(IReadOnlyList<StoreSku> skus) => Task.FromResult<IReadOnlyList<StoreProduct>>(new List<StoreProduct>());
            public Task<StorePurchase> PurchaseAsync(StoreSku sku, string accountToken) => throw new InvalidOperationException("billing client is gone");
            public Task<IReadOnlyList<StoreProof>> ListUnfinishedAsync() => Task.FromResult<IReadOnlyList<StoreProof>>(new List<StoreProof>());
            public Task<IReadOnlyList<StoreProof>> ListHistoryAsync() => Task.FromResult<IReadOnlyList<StoreProof>>(new List<StoreProof>());
            public Task FinishAsync(StoreProof proof, ServerGrantReceipt receipt) => Task.CompletedTask;
            public Task<StoreRefundStatus> BeginRefundRequestAsync(string transactionId) => Task.FromResult(StoreRefundStatus.Success);
        }

        [Test]
        public async Task NotConfiguredIsTheServersCode_AndTheStoreIsNeverOpened()
        {
            var rig = new Rig();
            rig.Shop.StartRefusal = ApiError(503, "store_not_configured");
            var krtu = await rig.Launch();
            var err = await Refused(() => krtu.Economy.PurchaseAsync("season-pass", Offer));
            Assert.That(err.Code, Is.EqualTo("store_not_configured"));
            Assert.That(rig.Store.BoughtTimes, Is.EqualTo(0));
            Assert.That((await rig.Records()).Count, Is.EqualTo(0));
            // control: configured, the same call buys
            rig.Shop.StartRefusal = null;
            Assert.That((await krtu.Economy.PurchaseAsync("season-pass", Offer)).Outcome, Is.EqualTo("COMPLETED"));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task PurchasesOff_TheStoreIsNeverOpened()
        {
            var rig = new Rig();
            var krtu = await rig.Launch();
            rig.Config["modules"] = new JObject { ["purchases"] = false };
            rig.BumpConfig();
            await krtu.RefreshConfigAsync();
            var err = await Refused(() => krtu.Economy.PurchaseAsync("season-pass", Offer));
            Assert.That(err.Code, Is.EqualTo("module_disabled"));
            Assert.That(rig.Log.Count("start"), Is.EqualTo(0));
            Assert.That(rig.Store.BoughtTimes, Is.EqualTo(0));
            // control: on again, the same call buys
            rig.Config["modules"] = new JObject { ["purchases"] = true };
            rig.BumpConfig();
            await krtu.RefreshConfigAsync();
            Assert.That((await krtu.Economy.PurchaseAsync("season-pass", Offer)).Outcome, Is.EqualTo("COMPLETED"));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task PlatformNotSupportedWithoutABridgeAndOffAPhone()
        {
            {
                var rig = new Rig();
                var krtu = await rig.Launch("IOS", withStore: false);
                Assert.That((await Refused(() => krtu.Economy.PurchaseAsync("season-pass", Offer))).Code, Is.EqualTo("platform_not_supported"));
                Assert.That((await Refused(() => krtu.Economy.GetStoreProductsAsync())).Code, Is.EqualTo("platform_not_supported"));
                Assert.That((await Refused(() => krtu.Economy.RestoreStorePurchasesAsync())).Code, Is.EqualTo("platform_not_supported"));
                Assert.That(rig.Log.Count("start"), Is.EqualTo(0));
                await krtu.ShutdownAsync();
            }
            {
                var rig = new Rig();
                var krtu = await rig.Launch("WINDOWS", withStore: false);
                // no store bridge and no overlay of the platform: nothing sells
                Assert.That((await Refused(() => krtu.Economy.PurchaseAsync("season-pass", Offer))).Code, Is.EqualTo("platform_not_supported"));
                Assert.That((await Refused(() => krtu.Economy.GetStoreProductsAsync())).Code, Is.EqualTo("platform_not_supported"));
                Assert.That(rig.Store.BoughtTimes, Is.EqualTo(0));
                Assert.That(rig.Log.Count("start"), Is.EqualTo(0));
                await krtu.ShutdownAsync();
            }
            {
                // control: the gate is the bridge, not the platform's name: a store bridge on a desktop platform sells
                var rig = new Rig();
                var krtu = await rig.Launch("WINDOWS");
                Assert.That((await krtu.Economy.PurchaseAsync("season-pass", Offer)).Outcome, Is.EqualTo("COMPLETED"));
                await krtu.ShutdownAsync();
            }
        }

        [Test]
        public async Task AnUnfinishedTransactionWithARecordIsSettledAtTheLaunch()
        {
            var rig = new Rig();
            await rig.LeftBehind(true);
            rig.Shop.RestoreAnswers["tx1"] = ("GRANTED", "ord_aaaaaaaaaaaaaaaaaaaa");
            var krtu = await rig.Launch();
            Assert.That(rig.Log.Count("proof:tx1"), Is.EqualTo(1));
            Assert.That(rig.Log.Count("finish:tx1:gr_ord_aaaaaaaaaaaaaaaaaaaa"), Is.EqualTo(1));
            Assert.That(rig.Store.Unfinished, Is.EqualTo(0));
            Assert.That((await rig.Records()).Count, Is.EqualTo(0));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AnUnfinishedTransactionWithNoRecordGoesThroughTheRestore()
        {
            var rig = new Rig();
            var proof = await rig.LeftBehind(false);
            rig.Shop.RestoreAnswers[proof.TransactionId] = ("GRANTED", "ord_aaaaaaaaaaaaaaaaaaaa");
            var krtu = await rig.Launch();
            Assert.That(rig.Shop.RestoreSizes.Count, Is.EqualTo(1));
            Assert.That(rig.Log.Count("finish:tx1:gr_ord_aaaaaaaaaaaaaaaaaaaa"), Is.EqualTo(1));
            Assert.That(rig.Store.Unfinished, Is.EqualTo(0));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ARestoreThatTheServerHoldsForReviewFinishesNothing()
        {
            var rig = new Rig();
            var proof = await rig.LeftBehind(false);
            rig.Shop.RestoreAnswers[proof.TransactionId] = ("REVIEW", "");
            var krtu = await rig.Launch();
            Assert.That(rig.Shop.RestoreSizes.Count, Is.EqualTo(1));
            Assert.That(rig.Log.Count("proof:"), Is.EqualTo(0));
            Assert.That(rig.Log.Count("finish:"), Is.EqualTo(0));
            Assert.That(rig.Store.Unfinished, Is.EqualTo(1));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ARestoreSendsThePiecesOf20AndReportsEachResult()
        {
            var rig = new Rig();
            for (var i = 0; i < 25; i++) rig.Store.History.Add(new StoreProof { Store = "APP_STORE", TransactionId = $"h{i}", ProductId = StoreProductId, Wire = new JObject { ["store"] = "APP_STORE", ["signedTransaction"] = $"h{i}" } });
            rig.Store.History.Add(rig.Store.History[0]); // the same transaction listed twice is sent once
            rig.Shop.RestoreAnswers["h3"] = ("REJECTED", "");
            var krtu = await rig.Launch();
            var results = await krtu.Economy.RestoreStorePurchasesAsync();
            Assert.That(rig.Shop.RestoreSizes, Is.EqualTo(new[] { 20, 5 }));
            Assert.That(results.Count, Is.EqualTo(25));
            Assert.That(results[3].Outcome, Is.EqualTo("REJECTED"));
            Assert.That(results[24].Index, Is.EqualTo(24));
            Assert.That(results[0].Outcome, Is.EqualTo("ALREADY"));
            // history transactions are finished already: nothing is sent as a proof and nothing is finished
            Assert.That(rig.Log.Count("finish:"), Is.EqualTo(0));
            await krtu.ShutdownAsync();
        }

        static void ListHistory(Rig rig, int count)
        {
            for (var i = 0; i < count; i++)
                rig.Store.History.Add(new StoreProof { Store = "APP_STORE", TransactionId = $"r{i}", ProductId = StoreProductId, Wire = new JObject { ["store"] = "APP_STORE", ["signedTransaction"] = $"r{i}" } });
        }

        [Test]
        public async Task ARestoreOfMoreTransactionsThanTheServerReadsAMinuteWaitsForItsPaceAndFinishes()
        {
            var rig = new Rig();
            ListHistory(rig, 230);
            rig.Shop.RestoreLimit = 100;
            foreach (var proof in rig.Store.History) rig.Shop.RestoreFinish[proof.TransactionId] = true;
            var krtu = await rig.Launch();
            var results = await krtu.Economy.RestoreStorePurchasesAsync();
            Assert.That(results.Count, Is.EqualTo(230), "every transaction was answered");
            Assert.That(results.Select(r => r.Index), Is.EqualTo(Enumerable.Range(0, 230)));
            Assert.That(rig.Shop.RestoreWaits.Count, Is.EqualTo(2), "it waited for the server's minute twice, as the server asked");
            Assert.That(rig.Shop.RestoreSizes.Sum(), Is.EqualTo(230), "and asked about no transaction twice");
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ARestoreThatRunsOutOfPatienceKeepsWhatTheServerAnsweredForTheNextOne()
        {
            var rig = new Rig();
            ListHistory(rig, 60);
            rig.Shop.RestoreLimit = 40;
            foreach (var proof in rig.Store.History) rig.Shop.RestoreFinish[proof.TransactionId] = true;
            var krtu = await rig.Launch();
            // the server answers 40 proofs and then keeps refusing: the waits end, the error is the server's, and what was answered is remembered
            rig.RestoreNeverLifts = true;
            var err = await Refused(() => krtu.Economy.RestoreStorePurchasesAsync());
            Assert.That(err.Code, Is.EqualTo("too_many_store_reads"));
            Assert.That(rig.Shop.RestoreWaits.Sum(), Is.EqualTo(10 * 60_000), "it waited as long as it may, and no longer");
            Assert.That(rig.Shop.RestoreSizes, Is.EqualTo(new[] { 20, 20 }));
            rig.RestoreNeverLifts = false;
            rig.Shop.RestoreUsed = 0;
            var results = await krtu.Economy.RestoreStorePurchasesAsync();
            Assert.That(results.Count, Is.EqualTo(60));
            Assert.That(rig.Shop.RestoreSizes, Is.EqualTo(new[] { 20, 20, 20 }), "the next restore asked only about the 20 left");
            await krtu.ShutdownAsync();
            // control: a transaction the server did not call final is asked again by the next restore
            var other = new Rig();
            ListHistory(other, 5);
            var again = await other.Launch();
            await again.Economy.RestoreStorePurchasesAsync();
            await again.Economy.RestoreStorePurchasesAsync();
            Assert.That(other.Shop.RestoreSizes, Is.EqualTo(new[] { 5, 5 }));
            await again.ShutdownAsync();
        }

        [Test]
        public async Task AFinalAnswerIsNotAskedAgainInTheSameRun_ControlOfThePreviousTest()
        {
            var rig = new Rig();
            ListHistory(rig, 5);
            foreach (var proof in rig.Store.History) rig.Shop.RestoreFinish[proof.TransactionId] = true;
            var krtu = await rig.Launch();
            var first = await krtu.Economy.RestoreStorePurchasesAsync();
            var second = await krtu.Economy.RestoreStorePurchasesAsync();
            Assert.That(rig.Shop.RestoreSizes, Is.EqualTo(new[] { 5 }), "the second restore asks about nothing the server called final");
            Assert.That(second.Count, Is.EqualTo(5));
            Assert.That(second.Select(r => r.Outcome), Is.EqualTo(first.Select(r => r.Outcome)));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ASoldTwiceCardTellsTheGame_AndOpensTheRefundOnlyOnThePlayersAction()
        {
            var rig = new Rig();
            rig.Shop.ProofDuplicate = new JObject { ["action"] = "REQUEST_REFUND", ["transactionId"] = "tx1" };
            var krtu = await rig.Launch();
            var told = new List<string>();
            krtu.Economy.DuplicatePurchase += purchase => told.Add($"{purchase.Duplicate!.Action}:{purchase.Id}");
            var result = await krtu.Economy.PurchaseAsync("season-pass", Offer);
            Assert.That(result.Outcome, Is.EqualTo("COMPLETED"));
            Assert.That(told, Is.EqualTo(new[] { "REQUEST_REFUND:ord_aaaaaaaaaaaaaaaaaaa1" }));
            Assert.That(rig.Store.Refunds, Is.Empty);
            var after = await krtu.Economy.BeginStoreRefundRequestAsync(result.Purchase!.Id);
            Assert.That(rig.Store.Refunds, Is.EqualTo(new[] { "tx1" }));
            Assert.That(rig.Shop.DuplicateRequests, Is.EqualTo(1));
            Assert.That(after.Id, Is.EqualTo(result.Purchase.Id));
            // the same purchase is told once per launch: a sync of it does not tell again
            await krtu.Economy.SyncPurchaseAsync(result.Purchase.Id);
            Assert.That(told.Count, Is.EqualTo(1));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task TwoOpenPurchasesOfOneProductWithProofsInReverseOrder_EachProofLandsOnTheOrderTheServerNames()
        {
            var rig = new Rig();
            await rig.TwoLeftBehind();
            // the store lists the second order's transaction first: a match by product would pair it with the first order
            rig.Shop.RestoreAnswers["tx1"] = ("GRANTED", "ord_bbbbbbbbbbbbbbbbbbbb");
            rig.Shop.RestoreAnswers["tx2"] = ("GRANTED", "ord_aaaaaaaaaaaaaaaaaaaa");
            var krtu = await rig.Launch();
            Assert.That(rig.Shop.TxnOrder["tx1"], Is.EqualTo("ord_bbbbbbbbbbbbbbbbbbbb"));
            Assert.That(rig.Shop.TxnOrder["tx2"], Is.EqualTo("ord_aaaaaaaaaaaaaaaaaaaa"));
            Assert.That(rig.Log.Count("finish:tx1:gr_ord_bbbbbbbbbbbbbbbbbbbb"), Is.EqualTo(1));
            Assert.That(rig.Log.Count("finish:tx2:gr_ord_aaaaaaaaaaaaaaaaaaaa"), Is.EqualTo(1));
            Assert.That(rig.Store.Unfinished, Is.EqualTo(0));
            Assert.That((await rig.Records()).Count, Is.EqualTo(0));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task EveryUnfinishedProofGoesToTheRestoreBeforeAnyProofIsSent()
        {
            var rig = new Rig();
            await rig.TwoLeftBehind();
            rig.Shop.RestoreAnswers["tx1"] = ("REVIEW", "");
            rig.Shop.RestoreAnswers["tx2"] = ("REVIEW", "");
            var krtu = await rig.Launch();
            Assert.That(rig.Shop.RestoreSizes, Is.EqualTo(new[] { 2 }));
            Assert.That(rig.Log.Count("proof:"), Is.EqualTo(0), "a transaction the server holds for review is not matched locally");
            Assert.That(rig.Store.Unfinished, Is.EqualTo(2));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task APendingRestoreThatNamesTheOrderIsSettledOnThatOrder()
        {
            var rig = new Rig();
            await rig.TwoLeftBehind();
            rig.Shop.RestoreAnswers["tx1"] = ("PENDING", "ord_bbbbbbbbbbbbbbbbbbbb");
            rig.Shop.RestoreAnswers["tx2"] = ("PENDING", "ord_aaaaaaaaaaaaaaaaaaaa");
            var krtu = await rig.Launch();
            Assert.That(rig.Shop.TxnOrder["tx1"], Is.EqualTo("ord_bbbbbbbbbbbbbbbbbbbb"));
            Assert.That(rig.Shop.TxnOrder["tx2"], Is.EqualTo("ord_aaaaaaaaaaaaaaaaaaaa"));
            Assert.That(rig.Store.Unfinished, Is.EqualTo(0));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task APendingRestoreThatNamesNoOrderFallsBackToTheProduct()
        {
            var rig = new Rig();
            await rig.LeftBehind(true);
            rig.Shop.RestoreAnswers["tx1"] = ("PENDING", "");
            var krtu = await rig.Launch();
            Assert.That(rig.Shop.TxnOrder["tx1"], Is.EqualTo("ord_aaaaaaaaaaaaaaaaaaaa"));
            Assert.That(rig.Store.Unfinished, Is.EqualTo(0));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AProductMatchTheServerRefusesFreesTheOrderForTheNextProof_AndFinishesNothing()
        {
            var rig = new Rig();
            await rig.LeftBehind(true);
            var second = rig.Store.MakeProof(StoreProductId);
            rig.Store.Open.Add(second);
            rig.Shop.RestoreAnswers["tx1"] = ("PENDING", "");
            rig.Shop.RestoreAnswers[second.TransactionId] = ("PENDING", "");
            rig.Shop.ProofRefusal = ApiError(409, "purchase_mismatch");
            var krtu = await rig.Launch();
            // the refused match released the order: the second transaction is tried on it as well, and neither is finished
            Assert.That(rig.Log.Count("proof:"), Is.EqualTo(2));
            Assert.That(rig.Log.Count("finish:"), Is.EqualTo(0));
            Assert.That(rig.Store.Unfinished, Is.EqualTo(2));
            await krtu.ShutdownAsync();
            // control: an accepted match keeps the order, the second transaction finds none
            var control = new Rig();
            await control.LeftBehind(true);
            var other = control.Store.MakeProof(StoreProductId);
            control.Store.Open.Add(other);
            control.Shop.RestoreAnswers["tx1"] = ("PENDING", "");
            control.Shop.RestoreAnswers[other.TransactionId] = ("PENDING", "");
            var accepted = await control.Launch();
            Assert.That(control.Log.Count("proof:"), Is.EqualTo(1));
            await accepted.ShutdownAsync();
        }

        [Test]
        public async Task ARefundSheetThePlayerSentTellsTheServer()
        {
            var rig = new Rig();
            rig.Shop.ProofDuplicate = new JObject { ["action"] = "REQUEST_REFUND", ["transactionId"] = "tx1" };
            var krtu = await rig.Launch();
            var result = await krtu.Economy.PurchaseAsync("season-pass", Offer);
            await krtu.Economy.BeginStoreRefundRequestAsync(result.Purchase!.Id);
            Assert.That(rig.Store.Refunds, Is.EqualTo(new[] { "tx1" }));
            Assert.That(rig.Shop.DuplicateRequests, Is.EqualTo(1));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ARefundSheetThePlayerClosedTellsTheServerNothing_AndOpensAgain()
        {
            var rig = new Rig();
            rig.Shop.ProofDuplicate = new JObject { ["action"] = "REQUEST_REFUND", ["transactionId"] = "tx1" };
            var krtu = await rig.Launch();
            var result = await krtu.Economy.PurchaseAsync("season-pass", Offer);
            rig.Store.RefundScript.Add(StoreRefundStatus.Cancelled);
            var after = await krtu.Economy.BeginStoreRefundRequestAsync(result.Purchase!.Id);
            Assert.That(after.Id, Is.EqualTo(result.Purchase.Id));
            Assert.That(after.Duplicate!.Action, Is.EqualTo("REQUEST_REFUND"));
            Assert.That(rig.Shop.DuplicateRequests, Is.EqualTo(0));
            // retryable: the next sheet the player sends is told to the server
            await krtu.Economy.BeginStoreRefundRequestAsync(result.Purchase.Id);
            Assert.That(rig.Store.Refunds.Count, Is.EqualTo(2));
            Assert.That(rig.Shop.DuplicateRequests, Is.EqualTo(1));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ARefundSheetThatFailedIsRefundUnavailable_AndTellsTheServerNothing()
        {
            var rig = new Rig();
            rig.Shop.ProofDuplicate = new JObject { ["action"] = "REQUEST_REFUND", ["transactionId"] = "tx1" };
            var krtu = await rig.Launch();
            var result = await krtu.Economy.PurchaseAsync("season-pass", Offer);
            rig.Store.RefundThrows = true;
            Assert.That((await Refused(() => krtu.Economy.BeginStoreRefundRequestAsync(result.Purchase!.Id))).Code, Is.EqualTo("refund_unavailable"));
            Assert.That(rig.Shop.DuplicateRequests, Is.EqualTo(0));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ARefundRequestForAPurchaseNotSoldTwiceIsRefused()
        {
            var rig = new Rig();
            var krtu = await rig.Launch();
            var result = await krtu.Economy.PurchaseAsync("season-pass", Offer);
            var err = await Refused(() => krtu.Economy.BeginStoreRefundRequestAsync(result.Purchase!.Id));
            Assert.That(err.Code, Is.EqualTo("refund_request_not_open"));
            Assert.That(rig.Store.Refunds, Is.Empty);
            Assert.That(rig.Shop.DuplicateRequests, Is.EqualTo(0));
            await krtu.ShutdownAsync();
        }

        static JObject CatalogOfOne(string type, JObject? googleOffer) => new JObject
        {
            ["products"] = new JArray(new JObject
            {
                ["key"] = "season-pass", ["name"] = "Season pass", ["type"] = type, ["seasonBound"] = false, ["contents"] = new JArray(), ["offerId"] = null, ["price"] = null,
                ["available"] = true, ["unavailable"] = null, ["store"] = new JObject { ["productId"] = StoreProductId }, ["storeExtras"] = googleOffer == null ? null : new JObject { ["offer"] = googleOffer },
            }),
            ["items"] = new JArray(),
            ["serverTime"] = Clock.IsoNow(),
        };

        static JObject Replacing(string productId, string mode) => new JObject { ["productId"] = productId, ["mode"] = mode, ["tokenHashes"] = new JArray("hash-a") };

        [Test]
        public async Task AStoresOwnExtrasOfTheOrderReachTheBridgeUnread()
        {
            var rig = new Rig();
            rig.Shop.StoreName = "GOOGLE_PLAY";
            rig.Shop.GoogleOffer = new JObject { ["basePlanId"] = "monthly", ["offerId"] = "intro" };
            rig.Shop.GoogleReplace = Replacing("old-sub", "DEFERRED");
            var krtu = await rig.Launch("ANDROID");
            Assert.That((await krtu.Economy.PurchaseAsync("season-pass", Offer)).Outcome, Is.EqualTo("COMPLETED"));
            var sku = rig.Store.AskedSkus.Single();
            Assert.That(sku.Id, Is.EqualTo(StoreProductId));
            Assert.That((string?)sku.Extras!["offer"]!["basePlanId"], Is.EqualTo("monthly"));
            Assert.That((string?)sku.Extras["offer"]!["offerId"], Is.EqualTo("intro"));
            Assert.That((string?)sku.Extras["replace"]!["productId"], Is.EqualTo("old-sub"));
            Assert.That((string?)sku.Extras["replace"]!["mode"], Is.EqualTo("DEFERRED"));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task TheCoreOpensWhateverTheBridgeIsGiven_AMalformedStoreExtrasAreTheBridgesToRefuseNotTheCores()
        {
            var rig = new Rig();
            rig.Shop.StoreName = "GOOGLE_PLAY";
            rig.Shop.GoogleOffer = new JObject { ["basePlanId"] = "yearly", ["offerId"] = null };
            rig.Shop.GoogleReplace = Replacing("old-sub", "NOT_A_MODE");
            var krtu = await rig.Launch("ANDROID");
            Assert.That((await krtu.Economy.PurchaseAsync("season-pass", Offer)).Outcome, Is.EqualTo("COMPLETED"));
            Assert.That(rig.Log.Count("bridge.purchase"), Is.EqualTo(1), "a store knows its own words; the core opened the store");
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task TheCheckoutNeverReadsTheCatalogAndAChangedCatalogChangesNothing()
        {
            var rig = new Rig();
            rig.Shop.StoreName = "GOOGLE_PLAY";
            rig.Shop.GoogleOffer = new JObject { ["basePlanId"] = "monthly", ["offerId"] = null };
            var catalogReads = 0;
            rig.Server.On("GET", "/v1/me/economy/catalog", _ =>
            {
                Interlocked.Increment(ref catalogReads);
                return FakeServer.Ok(CatalogOfOne("SUBSCRIPTION", new JObject { ["basePlanId"] = "yearly", ["offerId"] = "other" }));
            });
            var krtu = await rig.Launch("ANDROID");
            Assert.That((await krtu.Economy.PurchaseAsync("season-pass", Offer)).Outcome, Is.EqualTo("COMPLETED"));
            Assert.That(catalogReads, Is.EqualTo(0));
            var sku = rig.Store.AskedSkus.Single();
            Assert.That((string?)sku.Extras!["offer"]!["basePlanId"], Is.EqualTo("monthly"));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AnOrderWithNoExtrasCarriesNoneOfAnotherStoresWords()
        {
            var rig = new Rig();
            var krtu = await rig.Launch("IOS");
            Assert.That((await krtu.Economy.PurchaseAsync("season-pass", Offer)).Outcome, Is.EqualTo("COMPLETED"));
            var sku = rig.Store.AskedSkus.Single();
            Assert.That(sku.Extras, Is.Null, "the server sent no extras: the bridge is given none");
            Assert.That(sku.Subscription, Is.False, "an order alone does not say a product is a subscription; the store's bridge reads its own part");
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ADeferredReplacementTheStoreHoldsUntilTheRenewalEndsAwaitingTheTransaction()
        {
            var rig = new Rig();
            rig.Shop.StoreName = "GOOGLE_PLAY";
            rig.Shop.GoogleOffer = new JObject { ["basePlanId"] = "yearly", ["offerId"] = null };
            rig.Shop.GoogleReplace = Replacing("old-sub", "DEFERRED");
            rig.Store.Script.Add(new StorePurchase { Kind = StorePurchaseKind.Pending });
            var krtu = await rig.Launch("ANDROID");
            var result = await krtu.Economy.PurchaseAsync("season-pass", Offer);
            Assert.That(result.Outcome, Is.EqualTo("AWAITING_APPROVAL"));
            Assert.That(rig.Log.Count("proof:"), Is.EqualTo(0));
            // the renewal brings the new transaction: it is found as an unfinished purchase and sent
            rig.Store.Open.Add(rig.Store.MakeProof(StoreProductId));
            rig.Shop.SyncedTo = "COMPLETED";
            Assert.That((await krtu.Economy.SyncPurchaseAsync(result.Purchase!.Id)).Status, Is.EqualTo("COMPLETED"));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task TheStoreIsAskedForASubscriptionAsASubscription()
        {
            var rig = new Rig();
            rig.Server.On("GET", "/v1/me/economy/catalog", _ => FakeServer.Ok(CatalogOfOne("SUBSCRIPTION", new JObject { ["basePlanId"] = "monthly", ["offerId"] = null })));
            var krtu = await rig.Launch("ANDROID");
            await krtu.Economy.GetStoreProductsAsync();
            var listed = rig.Store.ListedSkus.Single();
            Assert.That(listed.Subscription, Is.True);
            Assert.That((string?)listed.Extras!["offer"]!["basePlanId"], Is.EqualTo("monthly"), "the catalog product's own extras go to the store's bridge unread");
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task TheCatalogsStoreProductsAreShownWithTheStoresPrices()
        {
            var rig = new Rig();
            rig.Server.On("GET", "/v1/me/economy/catalog", _ => FakeServer.Ok(new JObject
            {
                ["products"] = new JArray(new JObject
                {
                    ["key"] = "season-pass", ["name"] = "Season pass", ["seasonBound"] = true, ["contents"] = new JArray(), ["offerId"] = null, ["price"] = null,
                    ["available"] = true, ["unavailable"] = null, ["store"] = new JObject { ["productId"] = StoreProductId },
                }),
                ["items"] = new JArray(),
                ["serverTime"] = Clock.IsoNow(),
            }));
            var krtu = await rig.Launch();
            var catalog = await krtu.Economy.GetCatalogAsync();
            Assert.That(catalog.Products[0].StoreProductId, Is.EqualTo(StoreProductId));
            var products = await krtu.Economy.GetStoreProductsAsync();
            Assert.That(products.Count, Is.EqualTo(1));
            Assert.That(products[0].Id, Is.EqualTo(StoreProductId));
            Assert.That(products[0].LocalizedPrice, Is.EqualTo("$4.99"));
            Assert.That(await krtu.Economy.GetStoreStorefrontAsync(), Is.EqualTo("USA"));
            // the catalog of a phone session names the open session
            Assert.That(rig.Server.Calls.Where(c => c.Path == "/v1/me/economy/catalog").All(c => c.Query["sessionId"] == SessionId), Is.True);
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ACurrencyLineOfTheCatalogCarriesTheCurrencyAndTheAmount_ControlAnItemLineCarriesNone()
        {
            var rig = new Rig();
            rig.Server.On("GET", "/v1/me/economy/catalog", _ => FakeServer.Ok(new JObject
            {
                ["products"] = new JArray(new JObject
                {
                    ["key"] = "pack", ["name"] = "Pack", ["seasonBound"] = false, ["offerId"] = null, ["price"] = null, ["available"] = true, ["unavailable"] = null,
                    ["contents"] = new JArray(
                        new JObject { ["item"] = "venues", ["name"] = "Venues", ["kind"] = "DURABLE", ["qty"] = 1 },
                        new JObject { ["currency"] = "coin", ["amount"] = 500, ["name"] = "Coins", ["kind"] = "CURRENCY", ["qty"] = 1 }),
                }),
                ["items"] = new JArray(),
                ["serverTime"] = Clock.IsoNow(),
            }));
            var krtu = await rig.Launch();
            var lines = (await krtu.Economy.GetCatalogAsync()).Products[0].Contents;
            Assert.That(lines[0].Item, Is.EqualTo("venues"));
            Assert.That(lines[0].Currency, Is.Null);
            Assert.That(lines[0].Amount, Is.Null);
            Assert.That(lines[1].Kind, Is.EqualTo("CURRENCY"));
            Assert.That(lines[1].Item, Is.EqualTo(""));
            Assert.That(lines[1].Currency, Is.EqualTo("coin"));
            Assert.That(lines[1].Amount, Is.EqualTo(500L));
            await krtu.ShutdownAsync();
        }

        [Test]
        public void APurchaseListsItsItemEntriesAndItsCurrencyEntries()
        {
            var order = OrderJson("ord_a", "", "SUCCEEDED", "tok");
            order["granted"] = new JArray(
                new JObject { ["item"] = "venues", ["scope"] = null, ["instanceIds"] = new JArray(), ["qty"] = 2 },
                new JObject { ["currency"] = "coin", ["amount"] = 500 });
            var granted = EconomyParse.PurchaseFrom(order).Granted!;
            Assert.That(granted[0].Item, Is.EqualTo("venues"));
            Assert.That(granted[0].Qty, Is.EqualTo(2));
            Assert.That(granted[0].Currency, Is.Null);
            Assert.That(granted[1].Item, Is.EqualTo(""));
            Assert.That(granted[1].Qty, Is.Null);
            Assert.That(granted[1].Currency, Is.EqualTo("coin"));
            Assert.That(granted[1].Amount, Is.EqualTo(500L));
        }

        [Test]
        public async Task AnotherPlayerWhileTheStoreOpens_TheTransactionIsNotSentWithThem()
        {
            var rig = new Rig();
            KrtuworksClient? krtu = null;
            rig.Store.Script.Add(new StorePurchase { Kind = StorePurchaseKind.Purchased, Proof = rig.Store.MakeProof(StoreProductId) });
            var gate = new SwitchingStore(rig.Store, async () => await krtu!.SignOutAsync());
            krtu = await KrtuworksClient.InitializeAsync(rig.Server.Options(rig.Kv, null, o =>
            {
                o.Platform = "IOS";
                o.Sessions = true;
                o.StoreBridge = gate;
                o.AutoPlatformSignIn = false;
            }));
            await krtu.RefreshConfigAsync();
            await krtu.SignInAsGuestAsync("2000-01-01", Terms);
            await krtu.ReadyAsync();
            var err = await Refused(() => krtu.Economy.PurchaseAsync("season-pass", Offer));
            Assert.That(err.Code, Is.EqualTo("context_changed"));
            // the paid transaction stays unfinished in the store for the player it belongs to
            Assert.That(rig.Log.Count("proof:"), Is.EqualTo(0));
            Assert.That(rig.Log.Count("finish:"), Is.EqualTo(0));
            Assert.That(rig.Store.Unfinished, Is.EqualTo(1));
            await krtu.ShutdownAsync();
        }

        /// <summary>Runs <paramref name="beforeAnswer"/> while the store's sheet is open.</summary>
        sealed class SwitchingStore : IMobileStoreBridge
        {
            readonly FakeStore inner;

            public bool AppFinishes => inner.AppFinishes;
            readonly Func<Task> beforeAnswer;

            internal SwitchingStore(FakeStore inner, Func<Task> beforeAnswer)
            {
                this.inner = inner;
                this.beforeAnswer = beforeAnswer;
            }

            public Task<string> StorefrontAsync() => inner.StorefrontAsync();
            public Task<IReadOnlyList<StoreProduct>> ListProductsAsync(IReadOnlyList<StoreSku> skus) => inner.ListProductsAsync(skus);

            public async Task<StorePurchase> PurchaseAsync(StoreSku sku, string accountToken)
            {
                var bought = await inner.PurchaseAsync(sku, accountToken);
                await beforeAnswer();
                return bought;
            }

            public Task<IReadOnlyList<StoreProof>> ListUnfinishedAsync() => inner.ListUnfinishedAsync();
            public Task<IReadOnlyList<StoreProof>> ListHistoryAsync() => inner.ListHistoryAsync();
            public Task FinishAsync(StoreProof proof, ServerGrantReceipt receipt) => inner.FinishAsync(proof, receipt);
            public Task<StoreRefundStatus> BeginRefundRequestAsync(string transactionId) => inner.BeginRefundRequestAsync(transactionId);
        }

        // ── Game identity at the session open ─────────────────────────────────

        [Test]
        public async Task GameCenterProofRidesTheSessionOpen()
        {
            var rig = new Rig();
            rig.GiveGameCenterProof();
            var krtu = await rig.Launch("IOS");
            Assert.That(rig.Sessions.Count, Is.EqualTo(1));
            var sent = rig.Sessions[0]["platformProof"]!["gameCenter"]!;
            Assert.That((string?)sent["playerIdKind"], Is.EqualTo("GAME"));
            Assert.That((string?)sent["playerId"], Is.EqualTo("A:_abc"));
            Assert.That((string?)sent["teamPlayerId"], Is.EqualTo("T:xyz"));
            Assert.That((string?)sent["bundleId"], Is.EqualTo("com.test.buried"));
            Assert.That((string?)sent["publicKeyUrl"], Is.EqualTo("https://static.gc.apple.com/public-key/gc-prod-6.cer"));
            Assert.That((string?)sent["signature"], Is.EqualTo("c2ln"));
            Assert.That((string?)sent["salt"], Is.EqualTo("c2FsdA=="));
            Assert.That((long?)sent["timestamp"], Is.EqualTo(1_800_000_000_000L));
            Assert.That(sent["gamePlayerId"], Is.Null);
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task PlayGamesProofRidesTheSessionOpen()
        {
            var rig = new Rig();
            rig.Identity.Proof = PlayGames("4/0Abc");
            var krtu = await rig.Launch("ANDROID");
            Assert.That(rig.Sessions.Count, Is.EqualTo(1));
            Assert.That((string?)rig.Sessions[0]["platformProof"]!["playGames"]!["serverAuthCode"], Is.EqualTo("4/0Abc"));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task NoProofOpensTheSessionWithoutOne_AProofSendsExactlyWhatItSaysItIs()
        {
            {
                // the player is not signed in to the game service: no proof, the session still opens
                var rig = new Rig();
                var krtu = await rig.Launch("IOS");
                Assert.That(rig.Sessions.Count, Is.EqualTo(1));
                Assert.That(rig.Sessions[0]["platformProof"], Is.Null);
                Assert.That(rig.Identity.Asked, Is.GreaterThanOrEqualTo(1));
                await krtu.ShutdownAsync();
            }
            {
                // control: a bridge that was given sends its proof as the proof describes itself, whatever the platform's name
                var rig = new Rig();
                rig.Identity.Proof = PlayGames("4/0Abc");
                var krtu = await rig.Launch("IOS");
                Assert.That((string?)rig.Sessions[0]["platformProof"]!["playGames"]!["serverAuthCode"], Is.EqualTo("4/0Abc"));
                await krtu.ShutdownAsync();
            }
            {
                // no bridge was given: the identity is not asked and nothing is sent
                var rig = new Rig();
                var krtu = await KrtuworksClient.InitializeAsync(rig.Server.Options(rig.Kv, null, o =>
                {
                    o.Platform = "WINDOWS";
                    o.Sessions = true;
                    o.Delay = rig.Delay;
                }));
                await krtu.RefreshConfigAsync();
                if (krtu.Player == null) await krtu.SignInAsGuestAsync("2000-01-01", Terms);
                await krtu.ReadyAsync();
                Assert.That(rig.Sessions[0]["platformProof"], Is.Null);
                Assert.That(rig.Identity.Asked, Is.EqualTo(0));
                await krtu.ShutdownAsync();
            }
        }

        // ── Ads ───────────────────────────────────────────────────────────────

        [Test]
        public async Task AdsStatusListsThePlacementsAndTheBoostOffers()
        {
            var rig = new Rig();
            var krtu = await rig.Launch();
            var status = await krtu.Ads.GetStatusAsync();
            Assert.That(status.Enabled, Is.True);
            Assert.That(status.PlatformEligible, Is.True);
            Assert.That(status.Mode, Is.EqualTo(AdMode.Standard));
            Assert.That(status.AdFree, Is.False);
            Assert.That(status.SeasonPass, Is.True);
            Assert.That(rig.Server.Calls.Single(c => c.Path == "/v1/me/ads").Query["sessionId"], Is.EqualTo(SessionId));
            Assert.That(status.Placements.Select(p => p.Placement), Is.EqualTo(new[] { "level-complete", "extra-life", "crate", "double" }));
            var fullscreen = status.Placements[0];
            Assert.That(fullscreen.Type, Is.EqualTo("FULLSCREEN"));
            Assert.That(fullscreen.Available, Is.True);
            Assert.That(fullscreen.Reward, Is.Null);
            Assert.That(fullscreen.RemainingToday, Is.Null);
            var life = status.Placements[1];
            Assert.That(life.RewardKind, Is.EqualTo("FIXED"));
            Assert.That(life.Reward!.Currency, Is.EqualTo("coin"));
            Assert.That(life.Reward.Amount, Is.EqualTo(50));
            Assert.That(life.RemainingToday, Is.EqualTo(2));
            var crate = status.Placements[2];
            Assert.That(crate.Available, Is.False);
            Assert.That(crate.Reward!.Item, Is.EqualTo("key"));
            Assert.That(crate.Reward.Qty, Is.EqualTo(1));
            Assert.That(status.Placements[3].RewardKind, Is.EqualTo("BOOST"));
            Assert.That(status.Offers.Count, Is.EqualTo(1));
            Assert.That(status.Offers[0].TicketId, Is.EqualTo(TicketId));
            Assert.That(status.Offers[0].Placement, Is.EqualTo("double"));
            Assert.That(status.Offers[0].Reward.Amount, Is.EqualTo(20));
            Assert.That(status.Offers[0].StartBy, Is.EqualTo("2030-01-01T00:00:00Z"));
            Assert.That(status.Offers[0].Ref, Is.EqualTo("match:m1:seat:2"));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AFullScreenAdIsShownWithTheAdUnitTheServerNamed_ControlNoUnitIsNone()
        {
            var rig = new Rig();
            var krtu = await rig.Launch();
            Assert.That((await krtu.Ads.MomentAsync("level-complete", "level-1")).Outcome, Is.EqualTo(AdOutcome.Shown));
            rig.AdsShop.MomentFormat = "FULLSCREEN";
            Assert.That((await krtu.Ads.MomentAsync("level-complete", "level-2")).Outcome, Is.EqualTo(AdOutcome.Shown));
            CollectionAssert.AreEqual(new[] { "<none>", "ca-app-pub-1/from-server" }, rig.Ads.InterstitialUnits);
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AnAnswerThatWithholdsTheRightToShowCallsNoBridge_InAllThreeEntryPoints()
        {
            var rig = new Rig();
            rig.AdsShop.MayShow = false;
            var krtu = await rig.Launch();
            var moment = await krtu.Ads.MomentAsync("level-complete", "level-1");
            var fixedReward = await krtu.Ads.ShowRewardedAsync("extra-life");
            var boost = await krtu.Ads.ShowBoostAsync(TicketId);
            foreach (var result in new[] { moment, fixedReward, boost })
            {
                Assert.That(result.Outcome, Is.EqualTo(AdOutcome.Unavailable));
                Assert.That(result.Reason, Is.EqualTo("no_show"));
            }
            Assert.That(rig.Ads.Interstitials, Is.EqualTo(0));
            Assert.That(rig.Ads.Rewarded.Count, Is.EqualTo(0));
            Assert.That(rig.AdsShop.Outcomes.Count, Is.EqualTo(0), "no outcome is reported for an ad that was never shown");
            // control: the server allows it, each entry point makes exactly one bridge call
            rig.AdsShop.MayShow = true;
            Assert.That((await krtu.Ads.MomentAsync("level-complete", "level-2")).Outcome, Is.EqualTo(AdOutcome.Shown));
            Assert.That((await krtu.Ads.ShowRewardedAsync("extra-life")).Outcome, Is.EqualTo(AdOutcome.Shown));
            Assert.That((await krtu.Ads.ShowBoostAsync(TicketId)).Outcome, Is.EqualTo(AdOutcome.Shown));
            Assert.That(rig.Ads.Interstitials, Is.EqualTo(1));
            Assert.That(rig.Ads.Rewarded.Count, Is.EqualTo(2));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AReplayAfterALostAnswerThatWithholdsTheRightCallsNoBridge()
        {
            var rig = new Rig();
            rig.AdsShop.MayShow = false;
            rig.AdsShop.LoseFullscreenAnswers = 1;
            rig.AdsShop.LoseRewardedAnswers = 1;
            var krtu = await rig.Launch();
            var moment = await krtu.Ads.MomentAsync("level-complete", "level-1");
            Assert.That(moment.Outcome, Is.EqualTo(AdOutcome.Unavailable));
            Assert.That(moment.Reason, Is.EqualTo("replayed_not_showable"));
            Assert.That(rig.AdsShop.FullscreenClaims, Is.EqualTo(2));
            rig.AdsShop.LoseRewardedAnswers = 1;
            var fixedReward = await krtu.Ads.ShowRewardedAsync("extra-life");
            Assert.That(fixedReward.Reason, Is.EqualTo("replayed_not_showable"));
            rig.AdsShop.LoseRewardedAnswers = 1;
            var boost = await krtu.Ads.ShowBoostAsync(TicketId);
            Assert.That(boost.Reason, Is.EqualTo("replayed_not_showable"));
            Assert.That(rig.Ads.Interstitials, Is.EqualTo(0));
            Assert.That(rig.Ads.Rewarded.Count, Is.EqualTo(0));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ATicketReadReturnsTheTicketsOwnState()
        {
            var rig = new Rig();
            var krtu = await rig.Launch();
            var paid = await krtu.Ads.GetTicketAsync(TicketId);
            Assert.That(rig.Server.Calls.Last(c => c.Path == "/v1/me/ads/rewarded/" + TicketId).Query["sessionId"], Is.EqualTo(SessionId));
            Assert.That(paid.State, Is.EqualTo(AdTicketState.Paid));
            Assert.That(paid.TicketId, Is.EqualTo(TicketId));
            Assert.That(paid.Placement, Is.EqualTo("double"));
            Assert.That(paid.Kind, Is.EqualTo("BOOST"));
            Assert.That(paid.Reward.Amount, Is.EqualTo(50));
            Assert.That(paid.Ref, Is.EqualTo("match:m1:seat:2"));
            Assert.That(paid.StartBy, Is.EqualTo("2030-01-01T00:00:00Z"));
            Assert.That(paid.PaidAt, Is.EqualTo("2030-01-01T00:00:10Z"));
            foreach (var (wire, expected) in new[] { ("CLAIMED", AdTicketState.Claimed), ("FORFEIT", AdTicketState.Forfeit), ("ISSUED", AdTicketState.Issued), ("SOMETHING_NEW", AdTicketState.Unknown) })
            {
                rig.AdsShop.TicketState = wire;
                var read = await krtu.Ads.GetTicketAsync(TicketId);
                Assert.That(read.State, Is.EqualTo(expected), wire);
                Assert.That(read.PaidAt, Is.Null, wire);
            }
            var err = await Refused(() => krtu.Ads.GetTicketAsync("00000000-0000-4000-8000-0000000000ff"));
            Assert.That(err.Code, Is.EqualTo("ticket_not_found"));
            await krtu.ShutdownAsync();
        }

        [Test]
        public void TheMatchCallsAreGone()
        {
            var calls = typeof(Ads).GetMethods().Select(m => m.Name).ToList();
            foreach (var removed in new[] { "GetMatchAsync", "RunFullscreenAsync", "ClaimRewardedAsync", "WaitForBonusAsync" }) Assert.That(calls, Does.Not.Contain(removed), removed);
            // control: the placement calls are there
            foreach (var kept in new[] { "MomentAsync", "ShowRewardedAsync", "ShowBoostAsync", "GetStatusAsync" }) Assert.That(calls, Does.Contain(kept), kept);
            Assert.That(typeof(AdsStatus).GetField("CountedMatches"), Is.Null);
            Assert.That(typeof(AdResult).Assembly.GetType("Krtuworks.AdMatch"), Is.Null);
        }

        [TestCase("STANDARD", AdMode.Standard)]
        [TestCase("NON_PERSONALIZED", AdMode.NonPersonalized)]
        [TestCase("OFF", AdMode.Off)]
        [TestCase("SOMETHING_NEW", AdMode.Off)]
        [TestCase("", AdMode.Off)]
        public async Task TheAdModeIsReadFromTheStatus_AMissingOrUnknownOneIsOff(string wire, AdMode expected)
        {
            var rig = new Rig();
            rig.AdsShop.AdMode = wire;
            var krtu = await rig.Launch();
            Assert.That((await krtu.Ads.GetStatusAsync()).Mode, Is.EqualTo(expected));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ANonPersonalizedModeReachesTheBridgeOnEveryAd_StandardDoesNot()
        {
            var rig = new Rig();
            rig.AdsShop.AdMode = "NON_PERSONALIZED";
            var krtu = await rig.Launch();
            Assert.That((await krtu.Ads.MomentAsync("level-complete", "level-1")).Outcome, Is.EqualTo(AdOutcome.Shown));
            Assert.That((await krtu.Ads.ShowRewardedAsync("extra-life")).Outcome, Is.EqualTo(AdOutcome.Shown));
            Assert.That((await krtu.Ads.ShowBoostAsync(TicketId)).Outcome, Is.EqualTo(AdOutcome.Shown));
            Assert.That(rig.Ads.Flags, Is.EqualTo(new[] { true, true, true }));
            await krtu.ShutdownAsync();

            // control: the standard mode leaves the flag unset
            var standard = new Rig();
            var other = await standard.Launch();
            Assert.That((await other.Ads.MomentAsync("level-complete", "level-1")).Outcome, Is.EqualTo(AdOutcome.Shown));
            Assert.That((await other.Ads.ShowRewardedAsync("extra-life")).Outcome, Is.EqualTo(AdOutcome.Shown));
            Assert.That((await other.Ads.ShowBoostAsync(TicketId)).Outcome, Is.EqualTo(AdOutcome.Shown));
            Assert.That(standard.Ads.Flags, Is.EqualTo(new[] { false, false, false }));
            await other.ShutdownAsync();
        }

        [Test]
        public async Task AnOffModeCallsTheBridgeNeverAndReportsOrClaimsNothing_ControlStandardShows()
        {
            var rig = new Rig();
            rig.AdsShop.AdMode = "OFF";
            var krtu = await rig.Launch();
            foreach (var result in new[] { await krtu.Ads.MomentAsync("level-complete", "level-1"), await krtu.Ads.ShowRewardedAsync("extra-life"), await krtu.Ads.ShowBoostAsync(TicketId) })
            {
                Assert.That(result.Outcome, Is.EqualTo(AdOutcome.Unavailable));
                Assert.That(result.Reason, Is.EqualTo("ads_not_allowed"));
            }
            Assert.That(rig.Ads.Interstitials, Is.EqualTo(0));
            Assert.That(rig.Ads.Rewarded.Count, Is.EqualTo(0));
            Assert.That(rig.Ads.Forms, Is.EqualTo(0));
            Assert.That(rig.AdsShop.Moments.Count, Is.EqualTo(0));
            Assert.That(rig.AdsShop.FullscreenClaims, Is.EqualTo(0));
            Assert.That(rig.AdsShop.RewardedAsks.Count, Is.EqualTo(0));
            Assert.That(rig.AdsShop.BoostClaims.Count, Is.EqualTo(0));
            rig.AdsShop.AdMode = "STANDARD";
            Assert.That((await krtu.Ads.MomentAsync("level-complete", "level-1")).Outcome, Is.EqualTo(AdOutcome.Shown));
            Assert.That(rig.Ads.Interstitials, Is.EqualTo(1));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ADueMomentIsReportedWithItsSession_ClaimedWithARequestId_AndShownOnce()
        {
            var rig = new Rig();
            var krtu = await rig.Launch();
            var result = await krtu.Ads.MomentAsync("level-complete", "level-4");
            Assert.That(result.Outcome, Is.EqualTo(AdOutcome.Shown));
            Assert.That(rig.Ads.Interstitials, Is.EqualTo(1));
            var moment = rig.AdsShop.Moments.Single();
            Assert.That(moment.Properties().Select(p => p.Name).OrderBy(n => n), Is.EqualTo(new[] { "momentId", "placement", "sessionId" }));
            Assert.That((string?)moment["placement"], Is.EqualTo("level-complete"));
            Assert.That((string?)moment["sessionId"], Is.EqualTo(SessionId));
            Assert.That((string?)moment["momentId"], Is.EqualTo("level-4"));
            // the claim goes to the show id the moment answered, with the session and a request id of its own
            var claimCall = rig.Server.Calls.Single(c => c.Path.StartsWith("/v1/me/ads/fullscreen/"));
            Assert.That(claimCall.Path, Is.EqualTo("/v1/me/ads/fullscreen/00000000-0000-4000-8000-000000000001/claim"));
            var claim = rig.AdsShop.FullscreenBodies.Single();
            Assert.That(claim.Properties().Select(p => p.Name).OrderBy(n => n), Is.EqualTo(new[] { "requestId", "sessionId" }));
            Assert.That((string?)claim["sessionId"], Is.EqualTo(SessionId));
            Assert.That(Guid.TryParse((string?)claim["requestId"], out _), Is.True);
            Assert.That(rig.AdsShop.FullscreenClaims, Is.EqualTo(1));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AMomentThatIsNotDueShowsNothingAndClaimsNothing_ControlADueOneShows()
        {
            var rig = new Rig();
            rig.AdsShop.MomentShow = false;
            var krtu = await rig.Launch();
            var result = await krtu.Ads.MomentAsync("level-complete", "level-1");
            Assert.That(result.Outcome, Is.EqualTo(AdOutcome.Unavailable));
            Assert.That(result.Reason, Is.EqualTo("no_show"));
            Assert.That(rig.AdsShop.Moments.Count, Is.EqualTo(1));
            Assert.That(rig.AdsShop.FullscreenClaims, Is.EqualTo(0));
            Assert.That(rig.Ads.Interstitials, Is.EqualTo(0));
            Assert.That(rig.Ads.Forms + rig.Ads.Refreshes, Is.EqualTo(0), "no consent is asked for an ad that is not due");
            rig.AdsShop.MomentShow = true;
            Assert.That((await krtu.Ads.MomentAsync("level-complete", "level-2")).Outcome, Is.EqualTo(AdOutcome.Shown));
            Assert.That(rig.Ads.Interstitials, Is.EqualTo(1));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AMomentWhoseAnswerWasLostIsReportedAgainWithTheSameMomentId()
        {
            var rig = new Rig();
            rig.AdsShop.LoseMomentAnswers = 1;
            var krtu = await rig.Launch();
            var result = await krtu.Ads.MomentAsync("level-complete", "level-9");
            Assert.That(result.Outcome, Is.EqualTo(AdOutcome.Shown));
            Assert.That(rig.AdsShop.Moments.Count, Is.EqualTo(2));
            Assert.That(rig.AdsShop.Moments[0].ToString(), Is.EqualTo(rig.AdsShop.Moments[1].ToString()));
            Assert.That(rig.Ads.Interstitials, Is.EqualTo(1));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ADoubleClaimTheServerRefusesIsAResult_AndShowsNothing()
        {
            var rig = new Rig();
            // another device took the right between the moment and the claim
            rig.AdsShop.FullscreenRefusal = "ad_already_shown";
            var krtu = await rig.Launch();
            var result = await krtu.Ads.MomentAsync("level-complete", "level-1");
            Assert.That(result.Outcome, Is.EqualTo(AdOutcome.Unavailable));
            Assert.That(result.Reason, Is.EqualTo("ad_already_shown"));
            Assert.That(rig.Ads.Interstitials, Is.EqualTo(0));
            // control: the right free again, the same call shows
            rig.AdsShop.FullscreenRefusal = "";
            Assert.That((await krtu.Ads.MomentAsync("level-complete", "level-1")).Outcome, Is.EqualTo(AdOutcome.Shown));
            Assert.That(rig.Ads.Interstitials, Is.EqualTo(1));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ACloseOtherFullScreenOrAppOpenAdOfTheAccountIsNoAdNowForBothDisplayMethods()
        {
            var rig = new Rig();
            rig.AdsShop.ExtraPlacements.Add(Extra("open", "APP_OPEN"));
            rig.AdsShop.FullscreenRefusal = "ad_overlaps_other";
            var krtu = await rig.Launch();
            krtu.Ads.AppOpenCooldown = TimeSpan.Zero;
            krtu.Ads.AppOpenQuiet = TimeSpan.Zero;
            var moment = await krtu.Ads.MomentAsync("level-complete", "level-1");
            Assert.That(moment.Outcome, Is.EqualTo(AdOutcome.Unavailable));
            Assert.That(moment.Reason, Is.EqualTo("ad_overlaps_other"));
            rig.AdsShop.MomentFormat = "APP_OPEN";
            var open = await krtu.Ads.AppOpenAsync("open", AppOpenTrigger.ColdStart);
            Assert.That(open.Outcome, Is.EqualTo(AdOutcome.Unavailable));
            Assert.That(open.Reason, Is.EqualTo("ad_overlaps_other"));
            Assert.That(rig.Ads.Interstitials, Is.EqualTo(0));
            Assert.That(rig.Ads.AppOpens, Is.Empty);
            // control: the other ad is gone, the same calls show
            rig.AdsShop.FullscreenRefusal = "";
            Assert.That((await krtu.Ads.AppOpenAsync("open", AppOpenTrigger.Foreground)).Outcome, Is.EqualTo(AdOutcome.Shown));
            rig.AdsShop.MomentFormat = "FULLSCREEN";
            Assert.That((await krtu.Ads.MomentAsync("level-complete", "level-1")).Outcome, Is.EqualTo(AdOutcome.Shown));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ARefusalThatIsNotAnUnavailableRightReachesTheGame()
        {
            var rig = new Rig();
            rig.AdsShop.FullscreenRefusal = "age_unavailable";
            var krtu = await rig.Launch();
            var err = await Refused(() => krtu.Ads.MomentAsync("level-complete", "level-1"));
            Assert.That(err.Code, Is.EqualTo("age_unavailable"));
            Assert.That(rig.Ads.Interstitials, Is.EqualTo(0));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AClaimWhoseAnswerWasLostIsSentAgainWithTheSameRequestId_AndShownOnce()
        {
            var rig = new Rig();
            rig.AdsShop.LoseFullscreenAnswers = 1;
            var krtu = await rig.Launch();
            var result = await krtu.Ads.MomentAsync("level-complete", "level-1");
            Assert.That(result.Outcome, Is.EqualTo(AdOutcome.Shown));
            Assert.That(rig.AdsShop.FullscreenRequestIds.Count, Is.EqualTo(2));
            Assert.That(rig.AdsShop.FullscreenRequestIds[0], Is.EqualTo(rig.AdsShop.FullscreenRequestIds[1]));
            Assert.That(rig.Ads.Interstitials, Is.EqualTo(1));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AnAdThatCannotShowIsAResult_AndTheClaimStaysSpent()
        {
            var rig = new Rig();
            rig.Ads.Fails = true;
            var krtu = await rig.Launch();
            var result = await krtu.Ads.MomentAsync("level-complete", "level-1");
            Assert.That(result.Outcome, Is.EqualTo(AdOutcome.Failed));
            Assert.That(result.Reason, Is.EqualTo("no fill"));
            Assert.That(rig.AdsShop.FullscreenClaims, Is.EqualTo(1));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task WithoutConsentNothingIsClaimed()
        {
            var rig = new Rig();
            rig.Ads.State = AdConsent.Required;
            rig.Ads.AfterForm = AdConsent.Required;
            var krtu = await rig.Launch();
            var refused = await krtu.Ads.MomentAsync("level-complete", "level-1");
            Assert.That(refused.Outcome, Is.EqualTo(AdOutcome.Unavailable));
            Assert.That(refused.Reason, Is.EqualTo("consent"));
            Assert.That(rig.Ads.Forms, Is.EqualTo(1));
            Assert.That(rig.AdsShop.FullscreenClaims, Is.EqualTo(0));
            // a rewarded ad is not asked for either: its ticket would count against the day's limit
            var rewarded = await krtu.Ads.ShowRewardedAsync("extra-life");
            Assert.That(rewarded.Reason, Is.EqualTo("consent"));
            Assert.That((await krtu.Ads.ShowBoostAsync(TicketId)).Reason, Is.EqualTo("consent"));
            Assert.That(rig.AdsShop.RewardedAsks.Count, Is.EqualTo(0));
            Assert.That(rig.AdsShop.BoostClaims.Count, Is.EqualTo(0));
            // control: the player answers the form, the same calls go through
            rig.Ads.AfterForm = AdConsent.Obtained;
            Assert.That((await krtu.Ads.MomentAsync("level-complete", "level-1")).Outcome, Is.EqualTo(AdOutcome.Shown));
            Assert.That(rig.AdsShop.FullscreenClaims, Is.EqualTo(1));
            Assert.That((await krtu.Ads.ShowRewardedAsync("extra-life")).Outcome, Is.EqualTo(AdOutcome.Shown));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task TheConsentInformationIsRefreshedOncePerLaunchWhateverTheCachedState_TheFormShowsOnlyWhenRequired()
        {
            var rig = new Rig();
            rig.Ads.State = AdConsent.Obtained;
            var krtu = await rig.Launch();
            Assert.That((await krtu.Ads.MomentAsync("level-complete", "level-1")).Outcome, Is.EqualTo(AdOutcome.Shown));
            Assert.That(rig.Ads.Refreshes, Is.EqualTo(1), "an obtained answer is refreshed at the first ad of the launch");
            Assert.That(rig.Ads.Forms, Is.EqualTo(0), "the form is not shown when the refresh says it is not required");
            await krtu.Ads.MomentAsync("level-complete", "level-2");
            Assert.That(rig.Ads.Refreshes, Is.EqualTo(1), "once per launch, not per ad");
            await krtu.ShutdownAsync();
            // control: a state that is still required asks again at the next ad
            var required = new Rig();
            required.Ads.State = AdConsent.Required;
            required.Ads.AfterForm = AdConsent.Required;
            var again = await required.Launch();
            await again.Ads.MomentAsync("level-complete", "level-1");
            await again.Ads.MomentAsync("level-complete", "level-2");
            Assert.That(required.Ads.Forms, Is.EqualTo(2));
            await again.ShutdownAsync();
        }

        [Test]
        public async Task ThePrivacyOptionsEntryIsOfferedOnlyWhenTheRefreshedInformationRequiresIt()
        {
            var rig = new Rig();
            var krtu = await rig.Launch();
            Assert.That(await krtu.Ads.PrivacyOptionsRequiredAsync(), Is.False);
            Assert.That(rig.Ads.Refreshes, Is.EqualTo(1), "the entry is read after the launch's refresh");
            Assert.That(await krtu.Ads.ShowPrivacyOptionsAsync(), Is.False);
            Assert.That(rig.Ads.PrivacyForms, Is.EqualTo(0));
            rig.Ads.PrivacyRequired = true;
            Assert.That(await krtu.Ads.PrivacyOptionsRequiredAsync(), Is.True);
            Assert.That(await krtu.Ads.ShowPrivacyOptionsAsync(), Is.True);
            Assert.That(rig.Ads.PrivacyForms, Is.EqualTo(1));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task WithoutABridgeNothingIsAskedOfTheServerToClaim()
        {
            var rig = new Rig();
            var krtu = await rig.Launch("IOS", true, false);
            Assert.That((await Refused(() => krtu.Ads.MomentAsync("level-complete", "level-1"))).Code, Is.EqualTo("platform_not_supported"));
            Assert.That((await Refused(() => krtu.Ads.ShowRewardedAsync("extra-life"))).Code, Is.EqualTo("platform_not_supported"));
            Assert.That((await Refused(() => krtu.Ads.ShowBoostAsync(TicketId))).Code, Is.EqualTo("platform_not_supported"));
            Assert.That(rig.AdsShop.Moments.Count, Is.EqualTo(0));
            Assert.That(rig.AdsShop.FullscreenClaims, Is.EqualTo(0));
            Assert.That(rig.AdsShop.RewardedAsks.Count, Is.EqualTo(0));
            Assert.That(rig.AdsShop.BoostClaims.Count, Is.EqualTo(0));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AdsWithoutABridgeArePlatformNotSupported_ControlTheSameBridgeOnAnyPlatformWorks()
        {
            var rig = new Rig();
            var krtu = await rig.Launch("WINDOWS", withAds: false);
            Assert.That((await Refused(() => krtu.Ads.GetStatusAsync())).Code, Is.EqualTo("platform_not_supported"));
            Assert.That((await Refused(() => krtu.Ads.MomentAsync("level-complete", "level-1"))).Code, Is.EqualTo("platform_not_supported"));
            Assert.That((await Refused(() => krtu.Ads.ShowRewardedAsync("extra-life"))).Code, Is.EqualTo("platform_not_supported"));
            Assert.That((await Refused(() => krtu.Ads.ShowBoostAsync(TicketId))).Code, Is.EqualTo("platform_not_supported"));
            await krtu.ShutdownAsync();
            var other = new Rig();
            var withBridge = await other.Launch("WINDOWS");
            Assert.That((await withBridge.Ads.MomentAsync("level-complete", "level-1")).Outcome, Is.EqualTo(AdOutcome.Shown));
            await withBridge.ShutdownAsync();
        }

        [Test]
        public async Task WithTheAdsModuleOffNothingIsSentAndNothingShows_ControlOn()
        {
            var rig = new Rig();
            var krtu = await rig.Launch();
            Assert.That((await krtu.Ads.GetStatusAsync()).Enabled, Is.True);
            rig.Config["modules"] = new JObject { ["ads"] = false };
            rig.BumpConfig();
            await krtu.RefreshConfigAsync();
            var reads = rig.AdsShop.StatusReads;
            Assert.That((await Refused(() => krtu.Ads.GetStatusAsync())).Code, Is.EqualTo("module_disabled"));
            Assert.That((await Refused(() => krtu.Ads.MomentAsync("level-complete", "level-1"))).Code, Is.EqualTo("module_disabled"));
            Assert.That((await Refused(() => krtu.Ads.ShowRewardedAsync("extra-life"))).Code, Is.EqualTo("module_disabled"));
            Assert.That((await Refused(() => krtu.Ads.ShowBoostAsync(TicketId))).Code, Is.EqualTo("module_disabled"));
            Assert.That(rig.AdsShop.StatusReads, Is.EqualTo(reads));
            Assert.That(rig.Server.Calls.Any(c => c.Path.StartsWith("/v1/me/ads/")), Is.False);
            Assert.That(rig.Ads.Interstitials, Is.EqualTo(0));
            rig.Config["modules"] = new JObject { ["ads"] = true };
            rig.BumpConfig();
            await krtu.RefreshConfigAsync();
            Assert.That((await krtu.Ads.MomentAsync("level-complete", "level-1")).Outcome, Is.EqualTo(AdOutcome.Shown));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ARewardedAdIsAskedForByPlacement_ShownWithTheTicketsAdUnitAndData_AndTheOutcomeIsReported()
        {
            var rig = new Rig();
            var krtu = await rig.Launch();
            var result = await krtu.Ads.ShowRewardedAsync("extra-life");
            Assert.That(result.Outcome, Is.EqualTo(AdOutcome.Shown));
            Assert.That(result.TicketId, Is.EqualTo(TicketId));
            Assert.That(result.Reward!.Currency, Is.EqualTo("coin"));
            Assert.That(result.Reward.Amount, Is.EqualTo(50));
            var ask = rig.AdsShop.RewardedAsks.Single();
            Assert.That(ask.Properties().Select(p => p.Name).OrderBy(n => n), Is.EqualTo(new[] { "placement", "requestId", "sessionId" }));
            Assert.That((string?)ask["placement"], Is.EqualTo("extra-life"));
            Assert.That((string?)ask["sessionId"], Is.EqualTo(SessionId));
            Assert.That(Guid.TryParse((string?)ask["requestId"], out _), Is.True);
            // the ad unit of the ticket is the one the network gets, not one of the game's own settings
            Assert.That(rig.Ads.Rewarded.Single(), Is.EqualTo(new[] { "extra-life", "ca-app-pub-1/ticket-unit", TicketId, "0123456789abcdef0123456789abcdef" }));
            var (outcomeTicket, outcome) = rig.AdsShop.Outcomes.Single();
            Assert.That(outcomeTicket, Is.EqualTo(TicketId));
            Assert.That((string?)outcome["outcome"], Is.EqualTo("SHOWN"));
            Assert.That((string?)outcome["sessionId"], Is.EqualTo(SessionId));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ATicketWithoutAnAdUnitGivesTheBridgeNone_ItFallsBackToItsOwn()
        {
            var rig = new Rig();
            rig.AdsShop.TicketAdUnit = null;
            var krtu = await rig.Launch();
            Assert.That((await krtu.Ads.ShowRewardedAsync("extra-life")).Outcome, Is.EqualTo(AdOutcome.Shown));
            Assert.That(rig.Ads.Rewarded.Single()[1], Is.EqualTo("<none>"));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ARewardedAskWhoseAnswerWasLostIsSentAgainWithTheSameRequestId_AndShownOnce()
        {
            var rig = new Rig();
            rig.AdsShop.LoseRewardedAnswers = 1;
            var krtu = await rig.Launch();
            var result = await krtu.Ads.ShowRewardedAsync("extra-life");
            Assert.That(result.Outcome, Is.EqualTo(AdOutcome.Shown));
            Assert.That(rig.AdsShop.RewardedAsks.Count, Is.EqualTo(2));
            Assert.That((string?)rig.AdsShop.RewardedAsks[0]["requestId"], Is.EqualTo((string?)rig.AdsShop.RewardedAsks[1]["requestId"]));
            Assert.That(rig.Ads.Rewarded.Count, Is.EqualTo(1));
            // control: the next call is a new request id
            await krtu.Ads.ShowRewardedAsync("extra-life");
            Assert.That((string?)rig.AdsShop.RewardedAsks[2]["requestId"], Is.Not.EqualTo((string?)rig.AdsShop.RewardedAsks[0]["requestId"]));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ARewardedAdThatFailsReportsFailed_WithTheTicketThatWasSpent()
        {
            var rig = new Rig();
            rig.Ads.Fails = true;
            var krtu = await rig.Launch();
            var result = await krtu.Ads.ShowRewardedAsync("extra-life");
            Assert.That(result.Outcome, Is.EqualTo(AdOutcome.Failed));
            Assert.That(result.Reason, Is.EqualTo("no fill"));
            Assert.That(result.TicketId, Is.EqualTo(TicketId));
            Assert.That(rig.AdsShop.RewardedAsks.Count, Is.EqualTo(1));
            var (_, outcome) = rig.AdsShop.Outcomes.Single();
            Assert.That((string?)outcome["outcome"], Is.EqualTo("FAILED"));
            Assert.That((string?)outcome["reason"], Is.EqualTo("no fill"));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ARewardedAskTheServerRefusesForTheDayIsAResult_AnotherRefusalReachesTheGame()
        {
            var rig = new Rig();
            rig.AdsShop.RewardedRefusal = "daily_cap_reached";
            rig.AdsShop.RewardedRefusalStatus = 429;
            var krtu = await rig.Launch();
            var capped = await krtu.Ads.ShowRewardedAsync("extra-life");
            Assert.That(capped.Outcome, Is.EqualTo(AdOutcome.Unavailable));
            Assert.That(capped.Reason, Is.EqualTo("daily_cap_reached"));
            Assert.That(rig.Ads.Rewarded.Count, Is.EqualTo(0));
            Assert.That(rig.AdsShop.Outcomes.Count, Is.EqualTo(0));
            rig.AdsShop.RewardedRefusal = "placement_not_found";
            rig.AdsShop.RewardedRefusalStatus = 404;
            Assert.That((await Refused(() => krtu.Ads.ShowRewardedAsync("extra-life"))).Code, Is.EqualTo("placement_not_found"));
            var asks = rig.AdsShop.RewardedAsks.Count;
            var unknown = await krtu.Ads.ShowRewardedAsync("nope");
            Assert.That(unknown.Reason, Is.EqualTo("placement_not_found"), "a placement the status does not list has no network to choose a bridge by");
            Assert.That(rig.AdsShop.RewardedAsks.Count, Is.EqualTo(asks));
            Assert.That(rig.Ads.Rewarded.Count, Is.EqualTo(0));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ABoostIsClaimedByItsTicket_ShownWithTheTicketsPlacementAndAdUnit_AndTheOutcomeIsReported()
        {
            var rig = new Rig();
            var krtu = await rig.Launch();
            var result = await krtu.Ads.ShowBoostAsync(TicketId);
            Assert.That(result.Outcome, Is.EqualTo(AdOutcome.Shown));
            Assert.That(result.TicketId, Is.EqualTo(TicketId));
            Assert.That(result.Ref, Is.EqualTo("match:m1:seat:2"));
            var (claimedTicket, claim) = rig.AdsShop.BoostClaims.Single();
            Assert.That(claimedTicket, Is.EqualTo(TicketId));
            Assert.That(claim.Properties().Select(p => p.Name).OrderBy(n => n), Is.EqualTo(new[] { "requestId", "sessionId" }));
            Assert.That((string?)claim["sessionId"], Is.EqualTo(SessionId));
            Assert.That(rig.Server.Calls.Any(c => c.Path == $"/v1/me/ads/rewarded/{TicketId}/claim"), Is.True);
            Assert.That(rig.Ads.Rewarded.Single(), Is.EqualTo(new[] { "double", "ca-app-pub-1/ticket-unit", TicketId, "0123456789abcdef0123456789abcdef" }));
            Assert.That((string?)rig.AdsShop.Outcomes.Single().Body["outcome"], Is.EqualTo("SHOWN"));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ABoostTheServerRefusesIsAResultAndShowsNothing_ControlAnOpenOneShows()
        {
            var rig = new Rig();
            rig.AdsShop.RewardedRefusal = "ticket_expired";
            var krtu = await rig.Launch();
            var late = await krtu.Ads.ShowBoostAsync(TicketId);
            Assert.That(late.Outcome, Is.EqualTo(AdOutcome.Unavailable));
            Assert.That(late.Reason, Is.EqualTo("ticket_expired"));
            Assert.That(rig.Ads.Rewarded.Count, Is.EqualTo(0));
            Assert.That(rig.AdsShop.Outcomes.Count, Is.EqualTo(0));
            rig.AdsShop.RewardedRefusal = "";
            Assert.That((await krtu.Ads.ShowBoostAsync(TicketId)).Outcome, Is.EqualTo(AdOutcome.Shown));
            Assert.That(rig.Ads.Rewarded.Count, Is.EqualTo(1));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ABoostClaimWhoseAnswerWasLostIsSentAgainWithTheSameRequestId()
        {
            var rig = new Rig();
            rig.AdsShop.LoseRewardedAnswers = 1;
            var krtu = await rig.Launch();
            Assert.That((await krtu.Ads.ShowBoostAsync(TicketId)).Outcome, Is.EqualTo(AdOutcome.Shown));
            Assert.That(rig.AdsShop.BoostClaims.Count, Is.EqualTo(2));
            Assert.That((string?)rig.AdsShop.BoostClaims[0].Body["requestId"], Is.EqualTo((string?)rig.AdsShop.BoostClaims[1].Body["requestId"]));
            Assert.That(rig.Ads.Rewarded.Count, Is.EqualTo(1));
            await krtu.ShutdownAsync();
        }

        // ── Signing in with the phone's game identity, and the platform links ──

        [Test]
        public async Task SignInWithPlatformSendsTheGrantWithTheBridgesProof_AndPlaysAsTheLinkedAccount()
        {
            var rig = new Rig();
            rig.GiveGameCenterProof();
            var krtu = await rig.Launch("IOS");
            Assert.That(krtu.Player!.Subject, Is.EqualTo(Guest));
            var seen = rig.RoutePlatformGrant(true);
            var changes = new List<string>();
            krtu.IdentityChanged += change => changes.Add(change.Type);
            var player = await krtu.SignInWithPlatformAsync();
            Assert.That(player.Subject, Is.EqualTo("pw_linked_bbbbbbbbbbbb"));
            Assert.That(player.Kind, Is.EqualTo(PlayerKind.Account));
            Assert.That(krtu.Player!.Subject, Is.EqualTo("pw_linked_bbbbbbbbbbbb"));
            Assert.That(changes, Does.Contain("signed_in"));
            Assert.That(seen.Count, Is.EqualTo(1));
            Assert.That(seen[0].Field("provider"), Is.EqualTo("GAME_CENTER"));
            Assert.That(seen[0].Field("resource"), Is.EqualTo("https://dev.krtuworks.com"));
            var proof = JObject.Parse(seen[0].Field("proof")!);
            Assert.That((string?)proof["playerId"], Is.EqualTo("A:_abc"), "the grant's proof is the proof object, not the session's wrapped shape");
            Assert.That((string?)proof["signature"], Is.EqualTo("c2ln"));
            Assert.That(proof["gameCenter"], Is.Null);
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task SignInWithPlatform_AnAccountThatIsNotLinkedKeepsThePlayerAsTheyWere()
        {
            var rig = new Rig();
            rig.GiveGameCenterProof();
            var krtu = await rig.Launch("IOS");
            var seen = rig.RoutePlatformGrant(false);
            var err = await Refused(() => krtu.SignInWithPlatformAsync());
            Assert.That(err.Code, Is.EqualTo("invalid_grant"));
            Assert.That(seen.Count, Is.EqualTo(1));
            Assert.That(krtu.Player!.Subject, Is.EqualTo(Guest));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task SignInWithPlatform_WithoutAProofOrABridgeAsksNothingOfTheServer()
        {
            {
                // not signed in to the game service
                var rig = new Rig();
                var krtu = await rig.Launch("IOS");
                var seen = rig.RoutePlatformGrant(true);
                Assert.That((await Refused(() => krtu.SignInWithPlatformAsync())).Code, Is.EqualTo("platform_identity_unavailable"));
                Assert.That(seen, Is.Empty);
                Assert.That(krtu.Player!.Subject, Is.EqualTo(Guest));
                await krtu.ShutdownAsync();
            }
            {
                // no bridge in the options
                var server = new FakeServer();
                server.GuestRoutes();
                server.ConfigRoute(new JObject());
                var krtu = await KrtuworksClient.InitializeAsync(server.Options(null, null, o => o.Platform = "IOS"));
                Assert.That((await Refused(() => krtu.SignInWithPlatformAsync())).Code, Is.EqualTo("platform_identity_unavailable"));
                await krtu.ShutdownAsync();
            }
        }

        [Test]
        public async Task AutoPlatformSignIn_ALinkedAccountPlaysAtOnce_ControlsFallBackQuietly()
        {
            {
                var rig = new Rig();
                rig.GiveGameCenterProof();
                var seen = rig.RoutePlatformGrant(true);
                var krtu = await rig.Launch("IOS", autoSignIn: true);
                Assert.That(seen.Count, Is.EqualTo(1));
                Assert.That(krtu.Player!.Subject, Is.EqualTo("pw_linked_bbbbbbbbbbbb"));
                Assert.That(krtu.Player.Kind, Is.EqualTo(PlayerKind.Account));
                Assert.That(rig.Shop.Orders, Is.Empty);
                await krtu.ShutdownAsync();
            }
            {
                // no Krtuworks ID linked: no error, the launch goes on as without it
                var rig = new Rig();
                rig.GiveGameCenterProof();
                var seen = rig.RoutePlatformGrant(false);
                var krtu = await rig.Launch("IOS", autoSignIn: true);
                Assert.That(seen.Count, Is.EqualTo(1));
                Assert.That(krtu.Player!.Kind, Is.EqualTo(PlayerKind.Guest));
                await krtu.ShutdownAsync();
            }
            {
                // not configured by the studio: the same quiet fall back
                var rig = new Rig();
                rig.GiveGameCenterProof();
                var seen = rig.RoutePlatformGrant(false, "platform_identity_not_configured");
                var krtu = await rig.Launch("IOS", autoSignIn: true);
                Assert.That(seen.Count, Is.EqualTo(1));
                Assert.That(krtu.Player, Is.Not.Null);
                await krtu.ShutdownAsync();
            }
            {
                // control: the option off, the grant is never asked
                var rig = new Rig();
                rig.GiveGameCenterProof();
                var seen = rig.RoutePlatformGrant(true);
                var krtu = await rig.Launch("IOS", autoSignIn: false);
                Assert.That(seen, Is.Empty);
                await krtu.ShutdownAsync();
            }
            {
                // control: not signed in to the game service, nothing is asked of the server
                var rig = new Rig();
                var seen = rig.RoutePlatformGrant(true);
                var krtu = await rig.Launch("IOS", autoSignIn: true);
                Assert.That(seen, Is.Empty);
                await krtu.ShutdownAsync();
            }
        }

        const string TokensKey = "krtu:buried.test.native:tokens";

        [Test]
        public async Task AutoPlatformSignIn_TheFirstAndOnlyRecoveryWaitWaitsForTheRecoveryTheSignInsArrivalStarts_ControlItCompletesWithItDone()
        {
            // The launch's settle signs in with the game service while the app already waits: the arrival that sign-in chains starts the recovery of
            // a transaction the store still shows unfinished. One wait, the first and only, completes after that recovery, whose server answer is held here.
            var rig = new Rig();
            rig.GiveGameCenterProof();
            rig.RoutePlatformGrant(true);
            var proof = await rig.LeftBehind(false);
            rig.Shop.RestoreAnswers[proof.TransactionId] = ("REVIEW", "");
            rig.Shop.RestoreFinish[proof.TransactionId] = true;
            var restoreAnswer = new Hold();
            var restore = rig.Server.RouteFor("POST", "/v1/me/economy/store/restore");
            rig.Server.OnAsync("POST", "/v1/me/economy/store/restore", async call =>
            {
                await restoreAnswer.StopAsync();
                return await restore(call);
            });
            rig.Identity.Hold = new Hold();
            var krtu = await rig.Start("IOS", autoSignIn: true);
            Assert.That(await rig.Identity.Hold.ReachedSoon(), Is.True);
            var recovering = RecoveredThen(krtu, () => rig.Store.Unfinished);
            rig.Identity.Hold.Release();
            Assert.That(await restoreAnswer.ReachedSoon(), Is.True);
            var returnedBeforeTheRecovery = recovering.IsCompleted;
            restoreAnswer.Release();
            var unfinishedAtReturn = await recovering;
            Assert.That(returnedBeforeTheRecovery, Is.False);
            Assert.That(unfinishedAtReturn, Is.EqualTo(0));
            Assert.That(rig.Log.Count("finish:tx1:"), Is.EqualTo(1));
            Assert.That(krtu.Player!.Kind, Is.EqualTo(PlayerKind.Account));
            await krtu.ShutdownAsync();
        }

        static async Task<int> RecoveredThen(KrtuworksClient krtu, Func<int> seen)
        {
            await krtu.ReadyAsync();
            await krtu.Economy.Recovery;
            return seen();
        }

        [Test]
        public async Task AutoPlatformSignIn_APlayerWhoSignedOutOnPurposeIsNotSignedBackIn_AnExplicitSignInClearsIt()
        {
            var rig = new Rig();
            rig.GiveGameCenterProof();
            var seen = rig.RoutePlatformGrant(true);
            // control: never signed out, the launch asks for the grant
            var first = await rig.Launch("IOS", autoSignIn: true);
            Assert.That(seen.Count, Is.EqualTo(1));
            Assert.That(first.Player!.Kind, Is.EqualTo(PlayerKind.Account));
            await first.SignOutAsync();
            await first.ShutdownAsync();
            // signed out on purpose: the next launch asks for nothing
            var second = await rig.Launch("IOS", autoSignIn: true);
            Assert.That(seen.Count, Is.EqualTo(1));
            Assert.That(second.Player!.Kind, Is.EqualTo(PlayerKind.Guest));
            // the player's own sign-in with the game service clears the mark; losing the session without a sign-out leaves it clear
            Assert.That((await second.SignInWithPlatformAsync()).Kind, Is.EqualTo(PlayerKind.Account));
            Assert.That(seen.Count, Is.EqualTo(2));
            await second.ShutdownAsync();
            await rig.Kv.DeleteAsync(TokensKey);
            var third = await rig.Launch("IOS", autoSignIn: true);
            Assert.That(seen.Count, Is.EqualTo(3));
            await third.ShutdownAsync();
        }

        [Test]
        public async Task AutoPlatformSignIn_ASessionThatExpiredIsNotASignOut()
        {
            var rig = new Rig();
            rig.GiveGameCenterProof();
            var seen = rig.RoutePlatformGrant(true);
            var first = await rig.Launch("IOS", autoSignIn: true);
            Assert.That(seen.Count, Is.EqualTo(1));
            // the sign-in can no longer be renewed
            var tokens = JObject.Parse((await rig.Kv.GetAsync(TokensKey))!);
            tokens["refreshToken"] = null;
            tokens["accessExpiresAt"] = 0;
            await rig.Kv.SetAsync(TokensKey, tokens.ToString());
            rig.Server.On("GET", "/v1/me/economy", _ => ApiError(401, "token_expired"));
            var err = await Refused(() => first.Economy.GetInventoryAsync());
            Assert.That(err.Code, Is.EqualTo("signed_out"));
            Assert.That(first.Player, Is.Null);
            await first.ShutdownAsync();
            var second = await rig.Launch("IOS", autoSignIn: true);
            Assert.That(seen.Count, Is.EqualTo(2), "the grant is asked again: the player never signed out");
            await second.ShutdownAsync();
        }

        [Test]
        public async Task PlatformLinksAreListedAnsweredAndRemovedForAnAccountTheSessionProved()
        {
            var rig = new Rig();
            rig.GiveGameCenterProof();
            var removed = true;
            rig.Server.On("GET", "/v1/me/platform-links", _ => FakeServer.Ok(new JObject
            {
                ["links"] = new JArray(
                    new JObject { ["platform"] = "IOS", ["platformAccountId"] = "T:xyz", ["state"] = "ACTIVE" },
                    new JObject { ["platform"] = "STEAM", ["platformAccountId"] = "76561198000000302", ["state"] = "PENDING_CONSENT" },
                    new JObject { ["platform"] = "ANDROID", ["state"] = "ACTIVE" }),
            }));
            var bodies = new List<JObject>();
            rig.Server.On("POST", "/v1/me/platform-links/consent", call =>
            {
                bodies.Add(call.Json!);
                return FakeServer.Ok(new JObject { ["platformLink"] = new JObject { ["platform"] = "STEAM", ["platformAccountId"] = "76561198000000302", ["state"] = "ACTIVE" } });
            });
            rig.Server.On("POST", "/v1/me/platform-links/remove", call =>
            {
                bodies.Add(call.Json!);
                return FakeServer.Ok(new JObject { ["removed"] = removed });
            });
            var krtu = await rig.Launch("IOS");
            var links = await krtu.PlatformLinks.GetAsync();
            Assert.That(links.Count, Is.EqualTo(2), "an entry without an account id is not a link");
            Assert.That(links[0].PlatformAccountId, Is.EqualTo("T:xyz"));
            Assert.That(links[1].State, Is.EqualTo("PENDING_CONSENT"));

            var after = await krtu.PlatformLinks.ConsentAsync("STEAM", "76561198000000302", true);
            Assert.That(after.State, Is.EqualTo("ACTIVE"));
            Assert.That((string?)bodies[0]["sessionId"], Is.EqualTo(SessionId));
            Assert.That((string?)bodies[0]["platform"], Is.EqualTo("STEAM"));
            Assert.That((bool?)bodies[0]["allow"], Is.True);

            Assert.That(await krtu.PlatformLinks.RemoveAsync("IOS", "T:xyz"), Is.True);
            Assert.That((string?)bodies[1]["platformAccountId"], Is.EqualTo("T:xyz"));
            Assert.That((string?)bodies[1]["sessionId"], Is.EqualTo(SessionId));
            // control: the server says nothing was removed
            removed = false;
            Assert.That(await krtu.PlatformLinks.RemoveAsync("IOS", "T:other"), Is.False);
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ConsentForTheAccountTheSessionProvedUpdatesTheSessionsLink()
        {
            var rig = new Rig();
            rig.Server.On("POST", "/v1/sessions", _ => new Reply
            {
                Status = 201,
                Json = new JObject
                {
                    ["session"] = new JObject { ["id"] = SessionId, ["startedAt"] = Clock.IsoNow() },
                    ["heartbeatSeconds"] = 60,
                    ["platformLink"] = new JObject { ["platform"] = "IOS", ["platformAccountId"] = "T:xyz", ["state"] = "PENDING_CONSENT" },
                },
            });
            rig.Server.On("POST", "/v1/me/platform-links/consent", _ =>
                FakeServer.Ok(new JObject { ["platformLink"] = new JObject { ["platform"] = "IOS", ["platformAccountId"] = "T:xyz", ["state"] = "ACTIVE" } }));
            var krtu = await rig.Launch("IOS");
            Assert.That(krtu.PlatformLink!.State, Is.EqualTo("PENDING_CONSENT"));
            await krtu.PlatformLinks.ConsentAsync("IOS", "T:xyz", true);
            Assert.That(krtu.PlatformLink!.State, Is.EqualTo("ACTIVE"));
            // another account's answer leaves the session's link as it is
            rig.Server.On("POST", "/v1/me/platform-links/consent", _ =>
                FakeServer.Ok(new JObject { ["platformLink"] = new JObject { ["platform"] = "STEAM", ["platformAccountId"] = "76561198000000302", ["state"] = "REFUSED" } }));
            await krtu.PlatformLinks.ConsentAsync("STEAM", "76561198000000302", false);
            Assert.That(krtu.PlatformLink!.PlatformAccountId, Is.EqualTo("T:xyz"));
            Assert.That(krtu.PlatformLink.State, Is.EqualTo("ACTIVE"));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ConsentAndRemovalNeedAnOpenSession_WithSessionsOffNothingIsSent_ControlTheListNeedsNone()
        {
            var rig = new Rig();
            rig.Server.On("GET", "/v1/me/platform-links", _ => FakeServer.Ok(new JObject { ["links"] = new JArray() }));
            var krtu = await KrtuworksClient.InitializeAsync(rig.Server.Options(rig.Kv, null, o =>
            {
                o.Platform = "IOS";
                o.Sessions = false;
                o.AutoPlatformSignIn = false;
            }));
            await krtu.RefreshConfigAsync();
            await krtu.SignInAsGuestAsync("2000-01-01", Terms);
            await krtu.ReadyAsync();
            Assert.That(await krtu.PlatformLinks.GetAsync(), Is.Empty);
            Assert.That((await Refused(() => krtu.PlatformLinks.ConsentAsync("ANDROID", "A:abc", false))).Code, Is.EqualTo("session_not_open"));
            Assert.That((await Refused(() => krtu.PlatformLinks.RemoveAsync("ANDROID", "A:abc"))).Code, Is.EqualTo("session_not_open"));
            Assert.That(rig.Server.Calls.Count(c => c.Path.StartsWith("/v1/me/platform-links/")), Is.EqualTo(0));
            await krtu.ShutdownAsync();
        }

        // ── Ad networks and formats ────────────────────────────────────────────

        static JObject Extra(string placement, string type, string network = "ADMOB", bool available = true, bool unsupported = false, string? unit = "ca-app-pub-1/placement") =>
            new JObject { ["placement"] = placement, ["type"] = type, ["network"] = network, ["unit"] = unit, ["available"] = available, ["unsupported"] = unsupported };

        [Test]
        public async Task TheStatusReadSendsTheCapabilityReport_AndTheNewPlacementFieldsAreRead()
        {
            var rig = new Rig();
            rig.AdsShop.ExtraPlacements.Add(Extra("open", "APP_OPEN"));
            rig.AdsShop.ExtraPlacements[0]["intervalHours"] = 6;
            var krtu = await rig.Launch();
            var status = await krtu.Ads.GetStatusAsync();
            Assert.That(rig.AdsShop.Capabilities.Last(), Is.EqualTo("ADMOB:FULLSCREEN+REWARDED+APP_OPEN+BANNER"));
            var open = status.Placements.Single(p => p.Placement == "open");
            Assert.That(new object?[] { open.Type, open.Network, open.Unit, open.IntervalHours, open.Unsupported }, Is.EqualTo(new object?[] { "APP_OPEN", "ADMOB", "ca-app-pub-1/placement", 6, false }));
            var named = status.Placements.Single(p => p.Placement == "level-complete");
            Assert.That(new object?[] { named.Network, named.Unit, named.IntervalHours, named.Unsupported }, Is.EqualTo(new object?[] { "ADMOB", null, null, false }), "control: a placement reads the network the server names");
            Assert.That(krtu.Ads.Capabilities().Single().Formats, Is.EquivalentTo(new[] { "FULLSCREEN", "REWARDED", "APP_OPEN", "BANNER" }));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AnAppOpenAdIsReportedClaimedAndShownWithTheServersUnit_AFullScreenMomentIsRefusedForIt()
        {
            var rig = new Rig();
            rig.AdsShop.ExtraPlacements.Add(Extra("open", "APP_OPEN"));
            rig.AdsShop.MomentFormat = "APP_OPEN";
            var krtu = await rig.Launch();
            var result = await krtu.Ads.AppOpenAsync("open", AppOpenTrigger.ColdStart);
            Assert.That(result.Outcome, Is.EqualTo(AdOutcome.Shown));
            Assert.That(rig.Ads.AppOpens.Single(), Is.EqualTo(new[] { "open", "ca-app-pub-1/from-server" }));
            Assert.That(rig.AdsShop.Moments.Single()["placement"]!.ToString(), Is.EqualTo("open"));
            Assert.That((string)rig.AdsShop.Moments.Single()["momentId"]!, Does.StartWith("cold-"));
            Assert.That(rig.AdsShop.FullscreenClaims, Is.EqualTo(1));
            // control: a full-screen moment asked for an app-open placement reports nothing and shows nothing
            var wrong = await krtu.Ads.MomentAsync("open", "level-1");
            Assert.That(wrong.Reason, Is.EqualTo("use_app_open"));
            Assert.That(rig.AdsShop.Moments.Count, Is.EqualTo(1));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AnAppOpenWaitsOutTheCooldownAndTheQuietAfterAnotherAd_NothingIsAskedOfTheServer()
        {
            var rig = new Rig();
            rig.AdsShop.ExtraPlacements.Add(Extra("open", "APP_OPEN"));
            rig.AdsShop.MomentShow = false;
            var krtu = await rig.Launch();
            var first = await krtu.Ads.AppOpenAsync("open", AppOpenTrigger.ColdStart);
            Assert.That(first.Reason, Is.EqualTo("no_show"));
            var reads = rig.AdsShop.StatusReads;
            var again = await krtu.Ads.AppOpenAsync("open", AppOpenTrigger.Foreground);
            Assert.That(again.Reason, Is.EqualTo("cooldown"));
            Assert.That(rig.AdsShop.StatusReads, Is.EqualTo(reads));
            Assert.That(rig.AdsShop.Moments.Count, Is.EqualTo(1));
            // control: with the cooldown and the quiet time at zero the same call asks again
            krtu.Ads.AppOpenCooldown = TimeSpan.Zero;
            krtu.Ads.AppOpenQuiet = TimeSpan.Zero;
            Assert.That((await krtu.Ads.AppOpenAsync("open", AppOpenTrigger.Foreground)).Reason, Is.EqualTo("no_show"));
            Assert.That(rig.AdsShop.Moments.Count, Is.EqualTo(2));
            // the app coming back from a full-screen ad is not an app open
            krtu.Ads.AppOpenCooldown = TimeSpan.FromSeconds(30);
            krtu.Ads.AppOpenQuiet = TimeSpan.FromSeconds(10);
            rig.AdsShop.MomentShow = true;
            await krtu.Ads.MomentAsync("level-complete", "level-9");
            var afterAd = await krtu.Ads.AppOpenAsync("open", AppOpenTrigger.Foreground);
            Assert.That(afterAd.Reason, Is.EqualTo("cooldown"));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AFullScreenAndAnAppOpenAdNeverShowTogether()
        {
            var rig = new Rig();
            rig.AdsShop.ExtraPlacements.Add(Extra("open", "APP_OPEN"));
            rig.Ads.Hold = new TaskCompletionSource<bool>();
            var krtu = await rig.Launch();
            krtu.Ads.AppOpenCooldown = TimeSpan.Zero;
            krtu.Ads.AppOpenQuiet = TimeSpan.Zero;
            var onScreen = krtu.Ads.MomentAsync("level-complete", "level-1");
            await UntilAsync(() => rig.Ads.Interstitials == 1);
            var blockedOpen = await krtu.Ads.AppOpenAsync("open", AppOpenTrigger.Foreground);
            var blockedRewarded = await krtu.Ads.ShowRewardedAsync("extra-life");
            var blockedMoment = await krtu.Ads.MomentAsync("level-complete", "level-2");
            Assert.That(new[] { blockedOpen.Reason, blockedRewarded.Reason, blockedMoment.Reason }, Is.EqualTo(new[] { "another_ad_showing", "another_ad_showing", "another_ad_showing" }));
            Assert.That(rig.Ads.AppOpens.Count, Is.EqualTo(0));
            Assert.That(rig.AdsShop.Moments.Count, Is.EqualTo(1), "nothing was reported for the blocked ones");
            rig.Ads.Hold.SetResult(true);
            Assert.That((await onScreen).Outcome, Is.EqualTo(AdOutcome.Shown));
            Assert.That(rig.Ads.OverlapSeen, Is.EqualTo(0));
            // control: once it closed the full-screen path is free again
            Assert.That((await krtu.Ads.MomentAsync("level-complete", "level-3")).Outcome, Is.EqualTo(AdOutcome.Shown));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ABannerIsShownFromTheStatusAlone_ReportsItsImpressionsOnHide_AndIsLaidOutAgainOnAResize()
        {
            var rig = new Rig();
            rig.AdsShop.ExtraPlacements.Add(Extra("strip", "BANNER", unit: "ca-app-pub-1/banner"));
            var krtu = await rig.Launch();
            await krtu.Ads.OnScreenSizeChangedAsync();
            Assert.That(rig.Ads.Relayouts, Is.EqualTo(0), "no banner is up: nothing to lay out");
            var shown = await krtu.Ads.ShowBannerAsync("strip", BannerPosition.Top);
            Assert.That(shown.Outcome, Is.EqualTo(AdOutcome.Shown));
            Assert.That(rig.Ads.BannerShows.Single(), Is.EqualTo(new[] { "strip", "ca-app-pub-1/banner", "Top" }));
            Assert.That(rig.AdsShop.Moments.Count + rig.AdsShop.FullscreenClaims + rig.AdsShop.RewardedAsks.Count, Is.EqualTo(0), "a banner reports no moment and claims nothing");
            await krtu.Ads.OnScreenSizeChangedAsync();
            Assert.That(rig.Ads.Relayouts, Is.EqualTo(1));
            rig.Ads.PendingImpressions = 12;
            Assert.That(await krtu.Ads.HideBannerAsync("strip"), Is.True);
            Assert.That(rig.AdsShop.BannerReports.Single()["count"]!.Value<int>(), Is.EqualTo(12));
            Assert.That(rig.AdsShop.BannerReports.Single()["placement"]!.ToString(), Is.EqualTo("strip"));
            Assert.That(await krtu.Ads.DestroyBannerAsync("strip"), Is.True);
            Assert.That(rig.AdsShop.BannerReports.Count, Is.EqualTo(1), "control: no impressions, no report");
            await krtu.Ads.OnScreenSizeChangedAsync();
            Assert.That(rig.Ads.Relayouts, Is.EqualTo(1), "a destroyed banner is not laid out again");
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ABannerComesDownWhenThePlayerSignsOut_AndItsImpressionsGoUnderTheSessionThatCountedThem()
        {
            var rig = new Rig();
            rig.AdsShop.ExtraPlacements.Add(Extra("strip", "BANNER"));
            var krtu = await rig.Launch();
            Assert.That((await krtu.Ads.ShowBannerAsync("strip")).Outcome, Is.EqualTo(AdOutcome.Shown));
            rig.Ads.PendingImpressions = 7;
            await krtu.SignOutAsync();
            Assert.That(rig.Ads.BannerCalls, Does.Contain("destroy:strip"));
            var report = rig.AdsShop.BannerReports.Single();
            Assert.That(report["count"]!.Value<int>(), Is.EqualTo(7));
            Assert.That(report["sessionId"]!.ToString(), Is.EqualTo(SessionId));
            Assert.That(report["reportId"]!.ToString(), Is.Not.Empty);
            Assert.That(await rig.Kv.GetAsync($"krtu:buried.test.native:ads:banner"), Is.Null, "nothing is left to send");
            // control: the next player's banner is shown and counted on its own
            await krtu.SignInAsGuestAsync("2000-01-01", Terms);
            Assert.That((await krtu.Ads.ShowBannerAsync("strip")).Outcome, Is.EqualTo(AdOutcome.Shown));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ABannerComesDownWhenConsentIsWithdrawn_ButNotWhileItStands()
        {
            var rig = new Rig();
            rig.AdsShop.ExtraPlacements.Add(Extra("strip", "BANNER"));
            rig.Ads.PrivacyRequired = true;
            var krtu = await rig.Launch();
            await krtu.Ads.ShowBannerAsync("strip");
            await krtu.Ads.ShowPrivacyOptionsAsync();
            await krtu.Ads.RefreshBannersAsync();
            Assert.That(rig.Ads.BannerCalls, Does.Not.Contain("destroy:strip"), "control: consent still stands");
            rig.Ads.State = AdConsent.Required;
            await krtu.Ads.ShowPrivacyOptionsAsync();
            Assert.That(rig.Ads.BannerCalls, Does.Contain("destroy:strip"));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ABannerComesDownWhenTheAgeRuleTurnsAdsOff()
        {
            var rig = new Rig();
            rig.AdsShop.ExtraPlacements.Add(Extra("strip", "BANNER"));
            var krtu = await rig.Launch();
            await krtu.Ads.ShowBannerAsync("strip");
            await krtu.Ads.RefreshBannersAsync();
            Assert.That(rig.Ads.BannerCalls, Does.Not.Contain("destroy:strip"), "control: ads are on");
            rig.AdsShop.AdMode = "OFF";
            await krtu.Ads.RefreshBannersAsync();
            Assert.That(rig.Ads.BannerCalls, Does.Contain("destroy:strip"));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ABannerComesDownWhenAnAdFreeRightBeginsAndTheInventoryChanges()
        {
            var rig = new Rig();
            rig.AdsShop.ExtraPlacements.Add(Extra("strip", "BANNER"));
            var krtu = await rig.Launch();
            await krtu.Ads.ShowBannerAsync("strip");
            Assert.That(rig.Ads.BannerCalls, Does.Not.Contain("destroy:strip"), "control: ads still available");
            rig.AdsShop.ExtraPlacements[0]["available"] = false;
            await krtu.Economy.GetInventoryAsync();
            await UntilAsync(() => rig.Ads.BannerCalls.Contains("destroy:strip"));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ImpressionsNobodyAnsweredAreKeptForTwoWeeksAndNotLonger()
        {
            const long day = 24L * 60 * 60 * 1000;
            var rig = new Rig();
            rig.AdsShop.ExtraPlacements.Add(Extra("strip", "BANNER"));
            var krtu = await rig.Launch();
            await krtu.Ads.ShowBannerAsync("strip");
            rig.Ads.PendingImpressions = 5;
            rig.AdsShop.LoseBannerAnswers = 1;
            await krtu.Ads.HideBannerAsync("strip");
            Assert.That(rig.AdsShop.BannerReports.Count, Is.EqualTo(1));
            // control: thirteen days on, past the server's own week, the count is still kept and sent again under the same id (the server is the judge)
            Interlocked.Add(ref rig.Now, 13 * day);
            rig.AdsShop.LoseBannerAnswers = 1;
            await krtu.Ads.HideBannerAsync("strip");
            Assert.That(rig.AdsShop.BannerReports.Count, Is.EqualTo(2));
            Assert.That(rig.AdsShop.BannerReports[1]["reportId"]!.ToString(), Is.EqualTo(rig.AdsShop.BannerReports[0]["reportId"]!.ToString()));
            Assert.That(await rig.Kv.GetAsync("krtu:buried.test.native:ads:banner"), Is.Not.Null);
            // fifteen days after it was counted the device lets it go and sends nothing
            Interlocked.Add(ref rig.Now, 2 * day);
            await krtu.Ads.HideBannerAsync("strip");
            Assert.That(rig.AdsShop.BannerReports.Count, Is.EqualTo(2));
            Assert.That(await rig.Kv.GetAsync("krtu:buried.test.native:ads:banner"), Is.Null);
            await krtu.ShutdownAsync();
        }

        [TestCase(429)]
        [TestCase(408)]
        public async Task ABusyOrTimedOutAnswerKeepsTheCountAndTheSameReportGoesAgain(int status)
        {
            var rig = new Rig();
            rig.AdsShop.ExtraPlacements.Add(Extra("strip", "BANNER"));
            var krtu = await rig.Launch();
            await krtu.Ads.ShowBannerAsync("strip");
            rig.Ads.PendingImpressions = 6;
            rig.AdsShop.BannerFailStatus = status;
            await krtu.Ads.HideBannerAsync("strip");
            Assert.That(rig.AdsShop.BannerReports.Count, Is.EqualTo(1));
            Assert.That(await rig.Kv.GetAsync("krtu:buried.test.native:ads:banner"), Is.Not.Null, "kept");
            // control: the server answers, the same report with the same count goes through and nothing is left
            rig.AdsShop.BannerFailStatus = 0;
            await krtu.Ads.HideBannerAsync("strip");
            Assert.That(rig.AdsShop.BannerReports.Count, Is.EqualTo(2));
            Assert.That(rig.AdsShop.BannerReports[1]["reportId"]!.ToString(), Is.EqualTo(rig.AdsShop.BannerReports[0]["reportId"]!.ToString()));
            Assert.That(rig.AdsShop.BannerReports[1]["count"]!.Value<int>(), Is.EqualTo(6));
            Assert.That(await rig.Kv.GetAsync("krtu:buried.test.native:ads:banner"), Is.Null);
            await krtu.ShutdownAsync();
        }

        [TestCase(400)]
        [TestCase(403)]
        [TestCase(404)]
        [TestCase(409)]
        [TestCase(422)]
        public async Task AnyOtherRefusalDropsTheCount(int status)
        {
            var rig = new Rig();
            rig.AdsShop.ExtraPlacements.Add(Extra("strip", "BANNER"));
            var krtu = await rig.Launch();
            await krtu.Ads.ShowBannerAsync("strip");
            rig.Ads.PendingImpressions = 3;
            rig.AdsShop.BannerFailStatus = status;
            await krtu.Ads.HideBannerAsync("strip");
            Assert.That(rig.AdsShop.BannerReports.Count, Is.EqualTo(1));
            Assert.That(await rig.Kv.GetAsync("krtu:buried.test.native:ads:banner"), Is.Null);
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task TheLedgerKeepsAtMostFiveHundredEntriesAndTheOldestGoFirst()
        {
            // control: with 499 other entries the new count fits and every entry stays
            var rig = new Rig();
            rig.AdsShop.ExtraPlacements.Add(Extra("strip", "BANNER"));
            await rig.Kv.SetAsync("krtu:buried.test.native:ads:banner", Others(499, rig.Now));
            var krtu = await rig.Launch();
            await krtu.Ads.ShowBannerAsync("strip");
            rig.Ads.PendingImpressions = 1;
            rig.AdsShop.BannerFailStatus = 503;
            await krtu.Ads.HideBannerAsync("strip");
            var kept = JArray.Parse((await rig.Kv.GetAsync("krtu:buried.test.native:ads:banner"))!);
            Assert.That(kept.Count, Is.EqualTo(500));
            Assert.That(kept.Count(e => (string?)e["session"] == "old-0"), Is.EqualTo(1));
            await krtu.ShutdownAsync();

            // 500 others: the new count takes a place and the oldest entry (the one counted longest ago) goes
            rig = new Rig();
            rig.AdsShop.ExtraPlacements.Add(Extra("strip", "BANNER"));
            await rig.Kv.SetAsync("krtu:buried.test.native:ads:banner", Others(500, rig.Now));
            krtu = await rig.Launch();
            await krtu.Ads.ShowBannerAsync("strip");
            rig.Ads.PendingImpressions = 1;
            rig.AdsShop.BannerFailStatus = 503;
            await krtu.Ads.HideBannerAsync("strip");
            kept = JArray.Parse((await rig.Kv.GetAsync("krtu:buried.test.native:ads:banner"))!);
            Assert.That(kept.Count, Is.EqualTo(500));
            Assert.That(kept.Count(e => (string?)e["session"] == "old-499"), Is.EqualTo(0), "the oldest is gone");
            Assert.That(kept.Count(e => (string?)e["session"] == "old-0"), Is.EqualTo(1), "the newest of the others stays");
            Assert.That(kept.Count(e => (string?)e["session"] == SessionId), Is.EqualTo(1), "the new count stays");
            await krtu.ShutdownAsync();
        }

        /// <summary>A stored ledger of entries that belong to another account: old-0 counted most recently, the last the longest ago.</summary>
        static string Others(int count, long now) => new JArray(Enumerable.Range(0, count).Select(i => new JObject
        {
            ["owner"] = "someone-else", ["session"] = $"old-{i}", ["placement"] = "strip", ["count"] = 1, ["reportId"] = null, ["reportCount"] = 0, ["at"] = now - 1000 - i * 1000L,
        })).ToString(Newtonsoft.Json.Formatting.None);

        [Test]
        public async Task AServerErrorKeepsTheCountAndARefusalDropsIt()
        {
            var rig = new Rig();
            rig.AdsShop.ExtraPlacements.Add(Extra("strip", "BANNER"));
            var krtu = await rig.Launch();
            await krtu.Ads.ShowBannerAsync("strip");
            rig.Ads.PendingImpressions = 4;
            rig.AdsShop.BannerFailStatus = 503;
            await krtu.Ads.HideBannerAsync("strip");
            Assert.That(rig.AdsShop.BannerReports.Count, Is.EqualTo(1));
            Assert.That(await rig.Kv.GetAsync("krtu:buried.test.native:ads:banner"), Is.Not.Null);
            // control: the server answers again, the same report goes through and nothing is left
            rig.AdsShop.BannerFailStatus = 0;
            await krtu.Ads.HideBannerAsync("strip");
            Assert.That(rig.AdsShop.BannerReports.Count, Is.EqualTo(2));
            Assert.That(rig.AdsShop.BannerReports[1]["reportId"]!.ToString(), Is.EqualTo(rig.AdsShop.BannerReports[0]["reportId"]!.ToString()));
            Assert.That(rig.AdsShop.BannerReports[1]["count"]!.Value<int>(), Is.EqualTo(4));
            Assert.That(await rig.Kv.GetAsync("krtu:buried.test.native:ads:banner"), Is.Null);
            // a refusal limits nothing: the count is dropped
            await krtu.Ads.ShowBannerAsync("strip");
            rig.Ads.PendingImpressions = 2;
            rig.AdsShop.BannerFailStatus = 422;
            await krtu.Ads.HideBannerAsync("strip");
            Assert.That(rig.AdsShop.BannerReports.Count, Is.EqualTo(3));
            Assert.That(await rig.Kv.GetAsync("krtu:buried.test.native:ads:banner"), Is.Null);
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task CountsKeptAcrossASignOutAreSentWhenThePlayerSignsInAgain()
        {
            var rig = new Rig();
            rig.AdsShop.ExtraPlacements.Add(Extra("strip", "BANNER"));
            var krtu = await rig.Launch();
            await krtu.Ads.ShowBannerAsync("strip");
            rig.Ads.PendingImpressions = 7;
            rig.AdsShop.LoseBannerAnswers = 1;
            await krtu.SignOutAsync();
            Assert.That(rig.AdsShop.BannerReports.Count, Is.EqualTo(1));
            Assert.That(await rig.Kv.GetAsync("krtu:buried.test.native:ads:banner"), Is.Not.Null);
            await krtu.SignInAsGuestAsync("2000-01-01", Terms);
            await UntilAsync(() => rig.AdsShop.BannerReports.Count == 2);
            Assert.That(rig.AdsShop.BannerReports[1]["reportId"]!.ToString(), Is.EqualTo(rig.AdsShop.BannerReports[0]["reportId"]!.ToString()));
            Assert.That(rig.AdsShop.BannerReports[1]["count"]!.Value<int>(), Is.EqualTo(7));
            Assert.That(rig.AdsShop.BannerReports[1]["sessionId"]!.ToString(), Is.EqualTo(SessionId));
            await UntilEmptyAsync(rig.Kv, "krtu:buried.test.native:ads:banner");
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AnAdFreeRightThatJustBeganStillReportsTheImpressionsAlreadyShown()
        {
            var rig = new Rig();
            rig.AdsShop.ExtraPlacements.Add(Extra("strip", "BANNER"));
            var krtu = await rig.Launch();
            await krtu.Ads.ShowBannerAsync("strip");
            rig.Ads.PendingImpressions = 9;
            rig.AdsShop.ExtraPlacements[0]["available"] = false;
            await krtu.Economy.GetInventoryAsync();
            await UntilAsync(() => rig.AdsShop.BannerReports.Count == 1);
            Assert.That(rig.AdsShop.BannerReports[0]["count"]!.Value<int>(), Is.EqualTo(9));
            await UntilEmptyAsync(rig.Kv, "krtu:buried.test.native:ads:banner");
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task MoreThanAThousandImpressionsGoInTwoReportsAndNoneIsDropped()
        {
            var rig = new Rig();
            rig.AdsShop.ExtraPlacements.Add(Extra("strip", "BANNER"));
            var krtu = await rig.Launch();
            await krtu.Ads.ShowBannerAsync("strip");
            rig.Ads.PendingImpressions = 1001;
            await krtu.Ads.HideBannerAsync("strip");
            var counts = rig.AdsShop.BannerReports.Select(r => r["count"]!.Value<int>()).ToList();
            Assert.That(counts, Is.EqualTo(new[] { 1000, 1 }));
            Assert.That(rig.AdsShop.BannerReports.Select(r => r["reportId"]!.ToString()).Distinct().Count(), Is.EqualTo(2));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ALostBannerAnswerIsAskedAgainWithTheSameIdAndTheSameCount()
        {
            var rig = new Rig();
            rig.AdsShop.ExtraPlacements.Add(Extra("strip", "BANNER"));
            var krtu = await rig.Launch();
            await krtu.Ads.ShowBannerAsync("strip");
            rig.Ads.PendingImpressions = 5;
            rig.AdsShop.LoseBannerAnswers = 1;
            await krtu.Ads.HideBannerAsync("strip");
            Assert.That(rig.AdsShop.BannerReports.Count, Is.EqualTo(1));
            Assert.That(await rig.Kv.GetAsync("krtu:buried.test.native:ads:banner"), Is.Not.Null, "the count is kept");
            // more impressions come in meanwhile: they wait for their own report
            rig.Ads.PendingImpressions = 3;
            await krtu.Ads.HideBannerAsync("strip");
            var reports = rig.AdsShop.BannerReports;
            Assert.That(reports.Count, Is.EqualTo(3));
            Assert.That(reports[1]["reportId"]!.ToString(), Is.EqualTo(reports[0]["reportId"]!.ToString()));
            Assert.That(reports[1]["count"]!.Value<int>(), Is.EqualTo(5));
            Assert.That(reports[2]["count"]!.Value<int>(), Is.EqualTo(3));
            Assert.That(reports[2]["reportId"]!.ToString(), Is.Not.EqualTo(reports[0]["reportId"]!.ToString()));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ABannerIsShownWhileAFullScreenAdIsUp()
        {
            var rig = new Rig();
            rig.AdsShop.ExtraPlacements.Add(Extra("strip", "BANNER"));
            rig.Ads.Hold = new TaskCompletionSource<bool>();
            var krtu = await rig.Launch();
            var onScreen = krtu.Ads.MomentAsync("level-complete", "level-1");
            await UntilAsync(() => rig.Ads.Interstitials == 1);
            Assert.That((await krtu.Ads.ShowBannerAsync("strip")).Outcome, Is.EqualTo(AdOutcome.Shown));
            rig.Ads.Hold.SetResult(true);
            await onScreen;
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task APlacementOfAnotherNetworkOrAFormatTheBuildCannotShowIsNoFill_NothingIsReportedOrClaimed()
        {
            var rig = new Rig();
            rig.AdsShop.ExtraPlacements.Add(Extra("other", "FULLSCREEN", network: "OTHERNET"));
            rig.AdsShop.ExtraPlacements.Add(Extra("strip", "BANNER", unsupported: true));
            rig.AdsShop.ExtraPlacements.Add(Extra("open", "APP_OPEN"));
            rig.Ads.Formats = new List<string> { "FULLSCREEN", "REWARDED" };
            var krtu = await rig.Launch();
            krtu.Ads.AppOpenQuiet = TimeSpan.Zero;
            var other = await krtu.Ads.MomentAsync("other", "m1");
            var strip = await krtu.Ads.ShowBannerAsync("strip");
            var open = await krtu.Ads.AppOpenAsync("open", AppOpenTrigger.ColdStart);
            Assert.That(new[] { other.Reason, strip.Reason, open.Reason }, Is.EqualTo(new[] { "unsupported_network", "unsupported_network", "unsupported_network" }));
            Assert.That(new[] { other.Outcome, strip.Outcome, open.Outcome }, Is.All.EqualTo(AdOutcome.Unavailable));
            Assert.That(rig.AdsShop.Moments.Count + rig.AdsShop.FullscreenClaims, Is.EqualTo(0));
            Assert.That(rig.AdsShop.Capabilities.Last(), Is.EqualTo("ADMOB:FULLSCREEN+REWARDED"));
            // control: the placement the build can show goes through
            Assert.That((await krtu.Ads.MomentAsync("level-complete", "m2")).Outcome, Is.EqualTo(AdOutcome.Shown));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ABridgeThatIsOnlyAnIAdsBridgeServesFullScreenAndRewardedOfAdMob_TheNewFormatsAreNoBridge()
        {
            var rig = new Rig();
            rig.AdsShop.ExtraPlacements.Add(Extra("open", "APP_OPEN"));
            rig.AdsShop.ExtraPlacements.Add(Extra("strip", "BANNER"));
            var legacy = new LegacyAds();
            var krtu = await KrtuworksClient.InitializeAsync(rig.Server.Options(rig.Kv, null, o =>
            {
                o.Platform = "IOS";
                o.Sessions = true;
                o.AdsBridges = new IAdsBridge[] { legacy };
                o.Delay = rig.Delay;
                o.WallClockMs = () => Interlocked.Read(ref rig.Now);
            }));
            await krtu.RefreshConfigAsync();
            if (krtu.Player == null) await krtu.SignInAsGuestAsync("2000-01-01", Terms);
            await krtu.ReadyAsync();
            var capabilities = krtu.Ads.Capabilities();
            Assert.That(capabilities.Single().Network, Is.EqualTo("ADMOB"));
            Assert.That(capabilities.Single().Formats, Is.EquivalentTo(new[] { "FULLSCREEN", "REWARDED" }));
            Assert.That((await krtu.Ads.AppOpenAsync("open", AppOpenTrigger.ColdStart)).Reason, Is.EqualTo("unsupported_network"));
            Assert.That((await krtu.Ads.ShowBannerAsync("strip")).Reason, Is.EqualTo("unsupported_network"));
            Assert.That((await krtu.Ads.MomentAsync("level-complete", "m1")).Outcome, Is.EqualTo(AdOutcome.Shown), "control: the old formats work through it");
            await krtu.ShutdownAsync();
        }

        static async Task UntilEmptyAsync(MemoryStore kv, string key)
        {
            for (var i = 0; i < 500 && await kv.GetAsync(key) != null; i++) await Task.Delay(10);
            Assert.That(await kv.GetAsync(key), Is.Null, "the entry was never removed");
        }

        static async Task UntilAsync(Func<bool> condition)
        {
            for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(10);
            Assert.That(condition(), Is.True, "the condition never came true");
        }

        // ── A platform, a store and an ad network that exist only in these tests ─────

        [Test]
        public async Task APlatformAStoreAndAnAdNetworkInventedHereWorkEndToEndWithNoChangeToTheCore()
        {
            using (Platforms.Register(new PlatformDescriptor { Name = "ATARI", Kind = PlatformKind.Console, SignIn = PlatformSignIn.DeviceCode, Sale = PlatformSale.Store }))
            {
                var rig = new Rig();
                rig.Store.AppFinishes = false;
                rig.Shop.StoreName = "ATARI_SHOP";
                rig.Shop.GoogleOffer = new JObject { ["voucher"] = "v-1" };
                rig.Store.Script.Add(new StorePurchase
                {
                    Kind = StorePurchaseKind.Purchased,
                    Proof = new StoreProof { Store = "ATARI_SHOP", TransactionId = "AT-1", ProductId = StoreProductId, Wire = new JObject { ["store"] = "ATARI_SHOP", ["atariReceipt"] = "r-1" } },
                });
                rig.AdsShop.Network = "ATARINET";
                rig.Ads.Network = "ATARINET";
                var krtu = await rig.Launch("ATARI");
                Assert.That((await krtu.Economy.PurchaseAsync("season-pass", Offer)).Outcome, Is.EqualTo("COMPLETED"));
                Assert.That((string?)rig.Shop.ProofBodies.Single()["proof"]!["atariReceipt"], Is.EqualTo("r-1"), "the store's own proof reaches the server as the bridge built it");
                Assert.That((string?)rig.Store.AskedSkus.Single().Extras!["offer"]!["voucher"], Is.EqualTo("v-1"), "its extras reach its bridge unread");
                Assert.That(rig.Log.Count("finish:AT-1"), Is.EqualTo(1));
                Assert.That((await krtu.Ads.MomentAsync("level-complete", "m1")).Outcome, Is.EqualTo(AdOutcome.Shown));
                Assert.That(rig.Ads.Interstitials, Is.EqualTo(1));
                Assert.That(rig.AdsShop.Capabilities.Last(), Is.EqualTo("ATARINET:FULLSCREEN+REWARDED+APP_OPEN+BANNER"));
                await krtu.ShutdownAsync();
            }
        }

        [Test]
        public async Task APlacementIsShownThroughTheBridgeOfItsNetwork_ConsentBelongsToTheBridge_ANetworkWithNoBridgeOrNoNameGivesNoAdAndSaysWhy()
        {
            var rig = new Rig();
            var second = new FakeAds { Network = "OTHERNET" };
            rig.AdsShop.ExtraPlacements.Add(Extra("o-moment", "FULLSCREEN", network: "OTHERNET"));
            rig.AdsShop.ExtraPlacements.Add(Extra("lost", "FULLSCREEN", network: "NOBRIDGE"));
            rig.AdsShop.ExtraPlacements.Add(Extra("nameless", "FULLSCREEN", network: ""));
            var krtu = await rig.Launch("IOS", ads: new IAdsBridge[] { rig.Ads, second });
            Assert.That((await krtu.Ads.MomentAsync("level-complete", "m1")).Outcome, Is.EqualTo(AdOutcome.Shown));
            Assert.That((rig.Ads.Interstitials, second.Interstitials), Is.EqualTo((1, 0)));
            Assert.That((await krtu.Ads.MomentAsync("o-moment", "m2")).Outcome, Is.EqualTo(AdOutcome.Shown));
            Assert.That((rig.Ads.Interstitials, second.Interstitials), Is.EqualTo((1, 1)));
            Assert.That(rig.AdsShop.Capabilities.Last(), Is.EqualTo("ADMOB:FULLSCREEN+REWARDED+APP_OPEN+BANNER;OTHERNET:FULLSCREEN+REWARDED+APP_OPEN+BANNER"));
            var lost = await krtu.Ads.MomentAsync("lost", "m3");
            var nameless = await krtu.Ads.MomentAsync("nameless", "m4");
            Assert.That(new[] { lost.Reason, nameless.Reason }, Is.EqualTo(new[] { "unsupported_network", "unsupported_network" }), "no network is not AdMob");
            Assert.That(rig.AdsShop.Moments.Count, Is.EqualTo(2), "nothing was reported for them");
            // consent belongs to the network's bridge: one that refuses stops only its own placements
            second.State = AdConsent.Required;
            second.AfterForm = AdConsent.Required;
            Assert.That((await krtu.Ads.MomentAsync("o-moment", "m5")).Reason, Is.EqualTo("consent"));
            Assert.That((await krtu.Ads.MomentAsync("level-complete", "m6")).Outcome, Is.EqualTo(AdOutcome.Shown));
            Assert.That((rig.Ads.Forms, second.Forms), Is.EqualTo((0, 1)));
            await krtu.ShutdownAsync();
        }

        sealed class LegacyAds : IAdsBridge
        {
            public string Network => "ADMOB";
            public Task<AdConsent> ConsentAsync() => Task.FromResult(AdConsent.Obtained);
            public Task<AdConsent> RequestConsentAsync() => Task.FromResult(AdConsent.Obtained);
            public Task<bool> PrivacyOptionsRequiredAsync() => Task.FromResult(false);
            public Task<bool> ShowPrivacyOptionsAsync() => Task.FromResult(false);
            public Task<AdShow> ShowInterstitialAsync(string placement, string? adUnit, bool nonPersonalized) => Task.FromResult(new AdShow { Kind = AdShowKind.Shown });
            public Task<AdShow> ShowRewardedAsync(string placement, string? adUnit, string customData, string userId, bool nonPersonalized) => Task.FromResult(new AdShow { Kind = AdShowKind.Shown });
        }

        // ── Branches of the ads: lost answers, a player who left, the network's failures, the ledger ──

        [Test]
        public async Task AMomentWhoseAnswerIsLostTwiceIsNoAnswer_ControlOneLostOnceIsAskedAgain()
        {
            var rig = new Rig();
            var krtu = await rig.Launch();
            rig.AdsShop.LoseMomentAnswers = 2;
            var lost = await krtu.Ads.MomentAsync("level-complete", "level-9");
            Assert.That((lost.Outcome, lost.Reason), Is.EqualTo((AdOutcome.Unavailable, "no_answer")));
            Assert.That(rig.Ads.Interstitials, Is.EqualTo(0));
            rig.AdsShop.LoseMomentAnswers = 1;
            Assert.That((await krtu.Ads.MomentAsync("level-complete", "level-9")).Outcome, Is.EqualTo(AdOutcome.Shown));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ABannerTheNetworkLoadedForAPlayerWhoLeftComesDown_ControlOneForThePlayerWhoStaysStays()
        {
            var rig = new Rig();
            rig.AdsShop.ExtraPlacements.Add(Extra("strip", "BANNER"));
            var krtu = await rig.Launch();
            rig.Ads.WhileShowingBanner = () => krtu.SignOutAsync();
            var result = await krtu.Ads.ShowBannerAsync("strip");
            Assert.That((result.Outcome, result.Reason), Is.EqualTo((AdOutcome.Unavailable, "context_changed")));
            Assert.That(rig.Ads.BannerCalls, Does.Contain("destroy:strip"));
            await krtu.SignInAsGuestAsync("2000-01-01", Terms);
            rig.Ads.WhileShowingBanner = null;
            Assert.That((await krtu.Ads.ShowBannerAsync("strip")).Outcome, Is.EqualTo(AdOutcome.Shown));
            Assert.That(rig.Ads.BannerCalls.Count(c => c == "destroy:strip"), Is.EqualTo(1), "control: the banner of the player who stays is not taken down");
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ANetworkThatFailsToCountOrToTakeABannerDownDoesNotStopASignOut()
        {
            var rig = new Rig();
            rig.AdsShop.ExtraPlacements.Add(Extra("strip", "BANNER"));
            var krtu = await rig.Launch();
            await krtu.Ads.ShowBannerAsync("strip");
            rig.Ads.DestroyFails = true;
            rig.Ads.CountFails = true;
            await krtu.SignOutAsync();
            Assert.That(krtu.Player, Is.Null);
            Assert.That(rig.Ads.BannerCalls, Does.Contain("destroy:strip"));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ALedgerEntrySavedWithoutATimeStartsItsKeepNow_ADamagedLedgerIsStartedAgain()
        {
            var rig = new Rig();
            var krtu = await rig.Launch();
            const string key = "krtu:buried.test.native:ads:banner";
            await rig.Kv.SetAsync(key, "[{\"owner\":\"pw_other\",\"session\":\"s\",\"placement\":\"strip\",\"count\":3}]");
            await krtu.SignOutAsync();
            await krtu.SignInAsGuestAsync("2000-01-01", Terms);
            var kept = JArray.Parse((await rig.Kv.GetAsync(key))!);
            Assert.That(kept.Single()["at"]!.Value<long>(), Is.GreaterThan(0), "the entry of another player waits, with its keep started");
            await rig.Kv.SetAsync(key, "{broken");
            await krtu.SignOutAsync();
            await krtu.SignInAsGuestAsync("2000-01-01", Terms);
            Assert.That(rig.AdsShop.BannerReports, Is.Empty, "nothing to report from a ledger that cannot be read");
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ARewardedOutcomeTheServerCannotTakeDoesNotChangeTheResult()
        {
            var rig = new Rig();
            var krtu = await rig.Launch();
            rig.AdsShop.OutcomeFails = true;
            var result = await krtu.Ads.ShowRewardedAsync("extra-life");
            Assert.That(result.Outcome, Is.EqualTo(AdOutcome.Shown));
            await krtu.ShutdownAsync();
        }

        // ── Branches of the store flows: polling, a submitted proof, a restore of open transactions, the device's records ──

        [Test]
        public async Task AProcessingPurchaseIsAskedAgainUntilItIsFinal_AFailedAskIsTriedAgain_ControlOneThatNeverSettlesEndsPending()
        {
            var rig = new Rig();
            rig.Shop.ProofStatus = "PROCESSING";
            rig.Shop.SyncedTo = "COMPLETED";
            rig.Shop.SyncFailures = 1;
            var krtu = await rig.Launch();
            var result = await krtu.Economy.PurchaseAsync("season-pass", Offer);
            Assert.That(result.Outcome, Is.EqualTo("COMPLETED"));
            Assert.That(rig.Log.Count("sync"), Is.EqualTo(2), "the refused ask was repeated");
            await krtu.ShutdownAsync();

            var never = new Rig();
            never.Shop.ProofStatus = "PROCESSING";
            var waiting = await never.Launch();
            var pending = await waiting.Economy.PurchaseAsync("season-pass", Offer);
            Assert.That(pending.Outcome, Is.EqualTo("PENDING"));
            Assert.That(never.Log.Count("sync"), Is.GreaterThan(2));
            await waiting.ShutdownAsync();
        }

        [Test]
        public async Task AProofHandedToTheSdkIsSentAndFinishedWithTheReceipt_TheDeviceForgetsThePurchase()
        {
            var rig = new Rig();
            var proof = await rig.LeftBehind(true);
            var krtu = await rig.Launch();
            await rig.Store.FinishAsync(proof, new ServerGrantReceipt("x"));
            rig.Store.Open.Add(proof);
            await rig.Kv.SetAsync($"krtu:buried.test.native:store:pending:{Guest}", new JObject { ["req-left"] = new JObject { ["productKey"] = "season-pass", ["offerId"] = Offer, ["startedAt"] = Interlocked.Read(ref rig.Now), ["purchaseId"] = "ord_aaaaaaaaaaaaaaaaaaaa", ["storeProductId"] = StoreProductId } }.ToString());
            var purchase = await krtu.Economy.SubmitStoreProofAsync("ord_aaaaaaaaaaaaaaaaaaaa", proof);
            Assert.That(purchase.Status, Is.EqualTo("COMPLETED"));
            Assert.That(rig.Log.Count("finish:tx1:gr_ord_aaaaaaaaaaaaaaaaaaaa"), Is.GreaterThanOrEqualTo(1));
            Assert.That((await rig.Records()).Count, Is.EqualTo(0), "the record of the purchase is gone");
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ARestoreSendsTheOpenTransactionsOfAGrantedRowAsProofs_ControlAProofTheServerRefusesStaysUnfinished()
        {
            foreach (var refuse in new[] { false, true })
            {
                var rig = new Rig();
                var krtu = await rig.Launch();
                lock (rig.Shop.Gate) rig.Shop.Orders["req-left"] = OrderJson("ord_aaaaaaaaaaaaaaaaaaaa", "req-left", "AWAITING_STORE", "00000000-0000-4000-8000-000000000009");
                var proof = rig.Store.MakeProof(StoreProductId);
                rig.Store.Open.Add(proof);
                rig.Shop.RestoreAnswers[proof.TransactionId] = ("GRANTED", "ord_aaaaaaaaaaaaaaaaaaaa");
                if (refuse) rig.Shop.ProofRefusal = ApiError(409, "proof_mismatch");
                var results = await krtu.Economy.RestoreStorePurchasesAsync();
                Assert.That(results.Single().Outcome, Is.EqualTo("GRANTED"));
                Assert.That(rig.Store.Unfinished, Is.EqualTo(refuse ? 1 : 0), refuse ? "refused: left for the next launch" : "finished with the receipt");
                await krtu.ShutdownAsync();
            }
        }

        [Test]
        public async Task ADuplicateTheProofAnswerCarriesBesideThePurchaseIsToldToTheGame()
        {
            var rig = new Rig();
            rig.Shop.ProofDuplicateBody = new JObject { ["action"] = "REQUEST_REFUND", ["transactionId"] = "tx-dup" };
            var krtu = await rig.Launch();
            var told = new List<string>();
            krtu.Economy.DuplicatePurchase += p => told.Add(p.Duplicate!.TransactionId ?? "");
            await krtu.Economy.PurchaseAsync("season-pass", Offer);
            Assert.That(told, Is.EqualTo(new[] { "tx-dup" }));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AStoreThatCannotListItsTransactionsLeavesTheLaunchWorking()
        {
            var rig = new Rig();
            rig.Store.ListThrows = true;
            var krtu = await rig.Launch();
            Assert.That(krtu.Player, Is.Not.Null);
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ARecordWithNoPurchaseIsFoundInTheServersListWhenTheRequestArrived_DroppedWhenItNeverDidAndIsOld_KeptWhenFresh()
        {
            var rig = new Rig();
            lock (rig.Shop.Gate) rig.Shop.Orders["req-seen"] = OrderJson("ord_bbbbbbbbbbbbbbbbbbbb", "req-seen", "COMPLETED", "00000000-0000-4000-8000-000000000008");
            var now = Interlocked.Read(ref rig.Now);
            JObject Record(long startedAt) => new JObject { ["productKey"] = "season-pass", ["offerId"] = Offer, ["startedAt"] = startedAt, ["purchaseId"] = null, ["storeProductId"] = null };
            await rig.Kv.SetAsync($"krtu:buried.test.native:store:pending:{Guest}", new JObject { ["req-seen"] = Record(now), ["req-old"] = Record(now - 200_000), ["req-fresh"] = Record(now) }.ToString());
            var krtu = await rig.Launch();
            var kept = (await rig.Records()).Properties().Select(p => p.Name).ToList();
            Assert.That(kept, Is.EqualTo(new[] { "req-fresh" }), "the arrived request is settled and gone, the old unseen one dropped, the fresh unseen one waits");
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ADamagedRecordFileIsNoRecords_ControlOnlyTheNewestFourOfManyUnfinishedPurchasesAreKept()
        {
            var rig = new Rig();
            await rig.Kv.SetAsync($"krtu:buried.test.native:store:pending:{Guest}", "{broken");
            var krtu = await rig.Launch();
            Assert.That(krtu.Player, Is.Not.Null, "the launch went on with the damaged file");
            rig.Shop.LoseProofAnswers = 100;
            for (var i = 0; i < 5; i++) Assert.That((await krtu.Economy.PurchaseAsync("season-pass", Offer)).Outcome, Is.EqualTo("PENDING"));
            Assert.That((await rig.Records()).Count, Is.EqualTo(4));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AnOpenPurchaseOfAnotherProductIsNotContinued_ItsRefusalReachesTheGame()
        {
            var rig = new Rig { Shop = { OneOpen = true } };
            lock (rig.Shop.Gate)
            {
                var other = OrderJson("ord_cccccccccccccccccccc", "req-other", "AWAITING_STORE", "00000000-0000-4000-8000-000000000007");
                other["product"] = "another-product";
                rig.Shop.Orders["req-other"] = other;
            }
            var krtu = await rig.Launch();
            var err = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => krtu.Economy.PurchaseAsync("season-pass", Offer));
            Assert.That(err.Code, Is.EqualTo("purchase_in_progress"));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AnApprovedPurchaseWhoseProofTheServerRefusesStaysUnfinished_ARestoreThatFailsAtTheLaunchLeavesTheTransactionForTheNext()
        {
            var rig = new Rig();
            rig.Store.Script.Add(new StorePurchase { Kind = StorePurchaseKind.Pending });
            var krtu = await rig.Launch();
            var result = await krtu.Economy.PurchaseAsync("season-pass", Offer);
            rig.Store.Open.Add(rig.Store.MakeProof(StoreProductId));
            rig.Shop.SyncedTo = "COMPLETED";
            rig.Shop.ProofRefusal = ApiError(409, "proof_mismatch");
            var synced = await krtu.Economy.SyncPurchaseAsync(result.Purchase!.Id);
            Assert.That(synced.Status, Is.EqualTo("COMPLETED"));
            Assert.That(rig.Store.Unfinished, Is.EqualTo(1), "the transaction waits for the next try");
            await krtu.ShutdownAsync();

            var other = new Rig();
            await other.LeftBehind(false);
            other.Shop.RestoreFails = true;
            var launched = await other.Launch();
            Assert.That(other.Store.Unfinished, Is.EqualTo(1));
            await launched.ShutdownAsync();
        }
    }
}
