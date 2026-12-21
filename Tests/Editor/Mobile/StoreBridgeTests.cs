#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Krtuworks.Mobile;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>The store bridge over a native helper: what it sends the helper, what it makes of the answers, and the one rule that matters: it never finishes a transaction on its own.</summary>
    public class StoreBridgeTests
    {
        const string Jws = "eyJhbGciOiJFUzI1NiJ9.e30.c2ln";
        const string Token = "11111111-2222-3333-4444-555555555555";

        static string AppleProof(string id = "2000000123") => $"{{\"store\":\"APP_STORE\",\"transactionId\":\"{id}\",\"productId\":\"com.test.pass\",\"payload\":\"{Jws}\"}}";

        static string GoogleProof() => "{\"store\":\"GOOGLE_PLAY\",\"transactionId\":\"GPA.1\",\"productId\":\"com.test.pass\",\"payload\":\"opaque-purchase-token\"}";

        static JObject Offer(string basePlanId, string? offerId) => new JObject { ["basePlanId"] = basePlanId, ["offerId"] = offerId };

        static JObject Replacing(string productId, string mode, params string[] tokenHashes) => new JObject { ["productId"] = productId, ["mode"] = mode, ["tokenHashes"] = new JArray(tokenHashes.Length == 0 ? new[] { "hash-a" } : tokenHashes), ["accountTokens"] = new JArray("order-token-1"), ["accountTokensComplete"] = true };

        /// <summary>A sku with the store's own extras the way the server's order carries them: the Play offer and replacement are members of it.</summary>
        static StoreSku Sku(string id, bool subscription = false, JObject? offer = null, JObject? replace = null)
        {
            var extras = new JObject();
            if (offer != null) extras["offer"] = offer;
            if (replace != null) extras["replace"] = replace;
            return new StoreSku { Id = id, Subscription = subscription, Extras = offer != null || replace != null ? extras : null };
        }

        static ServerGrantReceipt Receipt() => new ServerGrantReceipt("grant-1");

        [Test]
        public async Task PurchaseGivesTheHelperTheProductAndTheOrderTokenAndTakesTheProofFromItsAnswer()
        {
            var native = new FakeNative().Answer("purchase", $"{{\"kind\":\"purchased\",\"proof\":{AppleProof()}}}");
            var result = await new AppStoreBridge(native).PurchaseAsync(Sku("com.test.pass"), Token);
            Assert.AreEqual(StorePurchaseKind.Purchased, result.Kind);
            Assert.AreEqual("APP_STORE", result.Proof!.Store);
            Assert.AreEqual("2000000123", result.Proof.TransactionId);
            Assert.AreEqual("com.test.pass", result.Proof.ProductId);
            Assert.AreEqual(Jws, (string?)result.Proof.Wire["signedTransaction"], "the signed transaction reaches the server exactly as the store gave it");
            Assert.AreEqual("APP_STORE", (string?)result.Proof.Wire["store"]);
            CollectionAssert.AreEqual(new[] { "com.test.pass", Token }, native.Calls.Single().Args);
        }

        [Test]
        public async Task AnAnswerWithoutAStoreNameTakesTheBridgesStore()
        {
            var native = new FakeNative().Answer("purchase", "{\"kind\":\"purchased\",\"proof\":{\"transactionId\":\"GPA.1\",\"productId\":\"p\",\"payload\":\"t\"}}");
            var result = await new GooglePlayBridge(native).PurchaseAsync(Sku("p"), Token);
            Assert.AreEqual("GOOGLE_PLAY", result.Proof!.Store);
        }

        [TestCase("pending", StorePurchaseKind.Pending)]
        [TestCase("cancelled", StorePurchaseKind.Cancelled)]
        [TestCase("failed", StorePurchaseKind.Failed)]
        [TestCase("something-new", StorePurchaseKind.Failed)]
        public async Task PurchaseKindsOtherThanPurchasedCarryNoProof(string kind, StorePurchaseKind expected)
        {
            var native = new FakeNative().Answer("purchase", $"{{\"kind\":\"{kind}\",\"reason\":\"why\"}}");
            var result = await new AppStoreBridge(native).PurchaseAsync(Sku("p"), Token);
            Assert.AreEqual(expected, result.Kind);
            Assert.IsNull(result.Proof);
            Assert.AreEqual("why", result.Reason);
        }

        [Test]
        public async Task APurchaseWithoutItsTransactionIsFailedNotPurchased()
        {
            var native = new FakeNative().Answer("purchase", "{\"kind\":\"purchased\"}");
            var result = await new AppStoreBridge(native).PurchaseAsync(Sku("p"), Token);
            Assert.AreEqual(StorePurchaseKind.Failed, result.Kind);
            Assert.IsNull(result.Proof);
        }

        [Test]
        public async Task AHelperThatCouldNotReachTheStoreIsAnExceptionWithItsCode()
        {
            var native = new FakeNative().Answer("purchase", "{\"error\":\"store_unavailable\"}");
            var failure = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => new GooglePlayBridge(native).PurchaseAsync(Sku("p"), Token));
            Assert.AreEqual("store_unavailable", failure.Code);
            var broken = new FakeNative().Answer("purchase", "not json");
            Assert.AreEqual("bridge_failed", (await AsyncAssert.ThrowsAsync<KrtuworksException>(() => new GooglePlayBridge(broken).PurchaseAsync(Sku("p"), Token))).Code);
        }

        [Test]
        public async Task UnfinishedAndHistoryListTheProofsAndAnEmptyAnswerIsAnEmptyList()
        {
            var native = new FakeNative()
                .Answer("listUnfinished", $"{{\"proofs\":[{AppleProof("1")},{AppleProof("2")}]}}")
                .Answer("listHistory", "{}");
            var bridge = new AppStoreBridge(native);
            CollectionAssert.AreEqual(new[] { "1", "2" }, (await bridge.ListUnfinishedAsync()).Select(p => p.TransactionId));
            Assert.AreEqual(0, (await bridge.ListHistoryAsync()).Count);
        }

        [Test]
        public async Task ProductsCarryTheStoresOwnPriceAndTheOptionalCurrencyStaysOptional()
        {
            var native = new FakeNative().Answer("listProducts",
                "{\"products\":[{\"id\":\"a\",\"title\":\"A\",\"localizedPrice\":\"$4.99\",\"currency\":\"USD\",\"priceMicros\":4990000},{\"id\":\"b\",\"title\":\"B\",\"localizedPrice\":\"3 TL\"}]}");
            var products = await new GooglePlayBridge(native).ListProductsAsync(new[] { Sku("a"), Sku("b", true, Offer("monthly", null)) });
            var asked = JArray.Parse(native.Calls.Single().Args[0]);
            CollectionAssert.AreEqual(new[] { "a", "b" }, asked.Select(t => (string?)t["id"]));
            CollectionAssert.AreEqual(new[] { "INAPP", "SUBS" }, asked.Select(t => (string?)t["type"]));
            Assert.AreEqual("monthly", (string?)asked[1]["basePlanId"]);
            Assert.AreEqual("$4.99", products[0].LocalizedPrice);
            Assert.AreEqual("USD", products[0].Currency);
            Assert.AreEqual(4990000L, products[0].PriceMicros);
            Assert.IsNull(products[1].Currency);
            Assert.IsNull(products[1].PriceMicros);
        }

        const string Trial = "{\"localizedPrice\":\"$0.00\",\"currency\":\"USD\",\"priceMicros\":0,\"period\":\"P7D\",\"cycles\":1,\"repeats\":false}";
        const string Monthly = "{\"localizedPrice\":\"$4.99\",\"currency\":\"USD\",\"priceMicros\":4990000,\"period\":\"P1M\",\"cycles\":0,\"repeats\":true}";

        async Task<IReadOnlyList<StoreProduct>> Listed(string phases)
        {
            var native = new FakeNative().Answer("listProducts", $"{{\"products\":[{{\"id\":\"a\",\"title\":\"A\",\"localizedPrice\":\"$4.99\",\"currency\":\"USD\",\"priceMicros\":4990000{phases}}}]}}");
            return await new GooglePlayBridge(native).ListProductsAsync(new[] { Sku("a") });
        }

        [Test]
        public async Task ASubscriptionsOfferComesAsOrderedPhasesAndTheRecurringPriceStaysTheProductsPrice()
        {
            var product = (await Listed($",\"phases\":[{Trial},{Monthly}]")).Single();
            Assert.AreEqual(2, product.Phases.Count);
            Assert.AreEqual("P7D", product.Phases[0].Period);
            Assert.AreEqual(0L, product.Phases[0].PriceMicros);
            Assert.AreEqual(1, product.Phases[0].Cycles);
            Assert.IsFalse(product.Phases[0].RepeatsUntilCancelled);
            Assert.AreEqual("$4.99", product.Phases[1].LocalizedPrice);
            Assert.AreEqual("USD", product.Phases[1].Currency);
            Assert.AreEqual(4990000L, product.Phases[1].PriceMicros);
            Assert.AreEqual("P1M", product.Phases[1].Period);
            Assert.AreEqual(0, product.Phases[1].Cycles);
            Assert.IsTrue(product.Phases[1].RepeatsUntilCancelled);
            Assert.AreEqual(4990000L, product.PriceMicros);
            // control: a one-time product has no phases
            Assert.AreEqual(0, (await Listed("")).Single().Phases.Count);
        }

        [TestCase("\"localizedPrice\":\"$0.00\",\"priceMicros\":0,\"cycles\":1,\"repeats\":false")]
        [TestCase("\"localizedPrice\":\"$0.00\",\"priceMicros\":0,\"period\":\"\",\"cycles\":1,\"repeats\":false")]
        [TestCase("\"localizedPrice\":\"$0.00\",\"period\":\"P7D\",\"cycles\":1,\"repeats\":false")]
        [TestCase("\"localizedPrice\":\"$0.00\",\"priceMicros\":0,\"period\":\"P7D\",\"cycles\":-1,\"repeats\":false")]
        [TestCase("\"localizedPrice\":\"$0.00\",\"priceMicros\":0,\"period\":\"P7D\",\"cycles\":1")]
        public async Task APhaseSpelledIncompletelyDropsTheWholeListSoItIsNeverReadAsAnotherOffer(string broken)
        {
            Assert.AreEqual(0, (await Listed($",\"phases\":[{{{broken}}},{Monthly}]")).Single().Phases.Count);
            Assert.AreEqual(2, (await Listed($",\"phases\":[{Trial},{Monthly}]")).Single().Phases.Count, "control: the same shape complete is kept");
        }

        [Test]
        public async Task TheAppStoreIsAskedWithPlainIdsAndNoSpec()
        {
            var native = new FakeNative().Answer("listProducts", "{\"products\":[]}");
            await new AppStoreBridge(native).ListProductsAsync(new[] { Sku("a", true) });
            CollectionAssert.AreEqual(new[] { "a" }, JArray.Parse(native.Calls.Single().Args[0]).Select(t => (string?)t));
        }

        [Test]
        public async Task APlaySubscriptionPurchaseCarriesItsBasePlanAndOffer()
        {
            var native = new FakeNative().Answer("purchase", "{\"kind\":\"cancelled\"}");
            var bridge = new GooglePlayBridge(native);
            await bridge.PurchaseAsync(Sku("sub", true, Offer("monthly", "intro")), Token);
            await bridge.PurchaseAsync(Sku("sub", true, Offer("yearly", null)), Token);
            await bridge.PurchaseAsync(Sku("pass"), Token);
            var specs = native.Calls.Select(c => JObject.Parse(c.Args[2])).ToList();
            Assert.AreEqual("SUBS", (string?)specs[0]["type"]);
            Assert.AreEqual("monthly", (string?)specs[0]["basePlanId"]);
            Assert.AreEqual("intro", (string?)specs[0]["offerId"]);
            Assert.AreEqual("yearly", (string?)specs[1]["basePlanId"]);
            Assert.AreEqual(JTokenType.Null, specs[1]["offerId"]!.Type);
            Assert.AreEqual("INAPP", (string?)specs[2]["type"]);
            Assert.IsNull(specs[2]["basePlanId"]);
        }

        [Test]
        public async Task APlayReplacementTravelsInTheSpecAndAnOrdinaryPurchaseHasNone()
        {
            var native = new FakeNative().Answer("purchase", "{\"kind\":\"cancelled\"}");
            var bridge = new GooglePlayBridge(native);
            var offer = Offer("yearly", null);
            await bridge.PurchaseAsync(Sku("sub", true, offer, Replacing("old-sub", GooglePlayBridge.Deferred)), Token);
            await bridge.PurchaseAsync(Sku("sub", true, offer), Token);
            var specs = native.Calls.Select(c => JObject.Parse(c.Args[2])).ToList();
            Assert.AreEqual("old-sub", (string?)specs[0]["replace"]!["productId"]);
            Assert.AreEqual("DEFERRED", (string?)specs[0]["replace"]!["mode"]);
            CollectionAssert.AreEqual(new[] { "hash-a" }, specs[0]["replace"]!["tokenHashes"]!.Select(h => (string?)h).ToList(), "the fingerprints of the held subscription's tokens reach the helper");
            CollectionAssert.AreEqual(new[] { "order-token-1" }, specs[0]["replace"]!["accountTokens"]!.Select(h => (string?)h).ToList(), "the account's order tokens reach the helper, which tells whose purchase it finds");
            Assert.IsTrue((bool)specs[0]["replace"]!["accountTokensComplete"]!, "and whether that list is every one");
            Assert.IsNull(specs[1]["replace"]);
        }

        [Test]
        public async Task StorefrontIsTheStoresCountryOrEmpty()
        {
            Assert.AreEqual("USA", await new AppStoreBridge(new FakeNative().Answer("storefront", "{\"country\":\"USA\"}")).StorefrontAsync());
            Assert.AreEqual("", await new AppStoreBridge(new FakeNative().Answer("storefront", "{}")).StorefrontAsync());
        }

        [Test]
        public async Task TheAppStoreTransactionIsFinishedByItsIdAndOnlyThen()
        {
            var native = new FakeNative().Answer("finish", "{}").Answer("purchase", $"{{\"kind\":\"purchased\",\"proof\":{AppleProof()}}}");
            var bridge = new AppStoreBridge(native);
            var bought = await bridge.PurchaseAsync(Sku("com.test.pass"), Token);
            Assert.AreEqual(0, native.Count("finish"), "paying never finishes the transaction");
            await bridge.FinishAsync(bought.Proof!, Receipt());
            var finish = native.Calls.Single(c => c.Method == "finish");
            CollectionAssert.AreEqual(new[] { "2000000123" }, finish.Args);
        }

        [Test]
        public async Task AFinishTheStoreRefusedIsAnExceptionSoItIsTriedAgain()
        {
            var native = new FakeNative().Answer("finish", "{\"error\":\"store_unavailable\"}");
            await AsyncAssert.ThrowsAsync<KrtuworksException>(() => new AppStoreBridge(native).FinishAsync(new StoreProof { TransactionId = "1" }, Receipt()));
        }

        [Test]
        public async Task GooglePurchasesAreAcknowledgedByTheServerSoFinishAndRefundAskNothingOfPlay()
        {
            var native = new FakeNative();
            var bridge = new GooglePlayBridge(native);
            var proof = new StoreProof { Store = "GOOGLE_PLAY", TransactionId = "GPA.1", ProductId = "p", Wire = new JObject { ["purchaseToken"] = "t" } };
            await bridge.FinishAsync(proof, Receipt());
            Assert.AreEqual(StoreRefundStatus.Success, await bridge.BeginRefundRequestAsync("GPA.1"));
            Assert.AreEqual(0, native.Calls.Count, "a Google purchase is not acknowledged, consumed or refunded from the app");
        }

        [Test]
        public async Task TheAppStoreRefundRequestOpensTheStoresSheetForTheTransaction()
        {
            var native = new FakeNative().Answer("beginRefundRequest", "{\"status\":\"success\"}");
            Assert.AreEqual(StoreRefundStatus.Success, await new AppStoreBridge(native).BeginRefundRequestAsync("2000000123"));
            CollectionAssert.AreEqual(new[] { "2000000123" }, native.Calls.Single().Args);
        }

        [Test]
        public async Task ASheetThePlayerClosedIsCancelled_ControlASentRequestIsSuccess()
        {
            var cancelled = new FakeNative().Answer("beginRefundRequest", "{\"status\":\"cancelled\"}");
            Assert.AreEqual(StoreRefundStatus.Cancelled, await new AppStoreBridge(cancelled).BeginRefundRequestAsync("1"));
            var sent = new FakeNative().Answer("beginRefundRequest", "{\"status\":\"success\"}");
            Assert.AreEqual(StoreRefundStatus.Success, await new AppStoreBridge(sent).BeginRefundRequestAsync("1"));
        }

        [Test]
        public async Task ASheetNobodyAnsweredIsCancelled_ASheetThatFailedOrSaidNothingIsAnError()
        {
            var timeout = new FakeNative().Answer("beginRefundRequest", "{\"error\":\"timeout\"}");
            Assert.AreEqual(StoreRefundStatus.Cancelled, await new AppStoreBridge(timeout).BeginRefundRequestAsync("1"));
            var failed = new FakeNative().Answer("beginRefundRequest", "{\"error\":\"refund_unavailable\"}");
            var err = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => new AppStoreBridge(failed).BeginRefundRequestAsync("1"));
            Assert.AreEqual("refund_unavailable", err.Code);
            var silent = new FakeNative().Answer("beginRefundRequest", "{}");
            await AsyncAssert.ThrowsAsync<KrtuworksException>(() => new AppStoreBridge(silent).BeginRefundRequestAsync("1"));
        }

        [Test]
        public async Task EachStoreBuildsItsOwnProofForTheServer()
        {
            var apple = await new AppStoreBridge(new FakeNative().Answer("purchase", $"{{\"kind\":\"purchased\",\"proof\":{AppleProof()}}}")).PurchaseAsync(Sku("com.test.pass"), Token);
            var google = await new GooglePlayBridge(new FakeNative().Answer("purchase", $"{{\"kind\":\"purchased\",\"proof\":{GoogleProof()}}}")).PurchaseAsync(Sku("com.test.pass"), Token);
            Assert.AreEqual(new JObject { ["store"] = "APP_STORE", ["signedTransaction"] = Jws }.ToString(), apple.Proof!.Wire.ToString());
            Assert.AreEqual(new JObject { ["store"] = "GOOGLE_PLAY", ["productId"] = "com.test.pass", ["purchaseToken"] = "opaque-purchase-token" }.ToString(), google.Proof!.Wire.ToString());
        }

        [Test]
        public void EachStoreSaysWhoFinishesItsTransactions()
        {
            Assert.IsTrue(new AppStoreBridge(new FakeNative()).AppFinishes, "StoreKit keeps a transaction open until the app finishes it");
            Assert.IsFalse(new GooglePlayBridge(new FakeNative()).AppFinishes, "the server acknowledges a Google purchase");
        }

        [TestCase("WITH_TIME_PRORATION", true, "old-sub")]
        [TestCase("DEFERRED", true, "")]
        [TestCase("DEFERRED", false, "old-sub")]
        public async Task APlayReplacementThePlayBridgeCannotDoExactlyAsNamedFailsBeforeThePlayStoreIsOpened(string mode, bool withOffer, string productId)
        {
            var native = new FakeNative().Answer("purchase", "{\"kind\":\"cancelled\"}");
            var result = await new GooglePlayBridge(native).PurchaseAsync(Sku("sub", true, withOffer ? Offer("yearly", null) : null, Replacing(productId, mode)), Token);
            Assert.AreEqual(StorePurchaseKind.Failed, result.Kind);
            Assert.AreNotEqual("", result.Reason);
            Assert.AreEqual(0, native.Calls.Count, "nothing was opened");
            // control: the same replacement named exactly is opened
            var control = new FakeNative().Answer("purchase", "{\"kind\":\"cancelled\"}");
            Assert.AreEqual(StorePurchaseKind.Cancelled, (await new GooglePlayBridge(control).PurchaseAsync(Sku("sub", true, Offer("yearly", null), Replacing("old-sub", "CHARGE_FULL_PRICE")), Token)).Kind);
            Assert.AreEqual(1, control.Calls.Count);
        }

        [TestCase("missing")]
        [TestCase("empty")]
        [TestCase("not text")]
        public async Task AReplacementWithoutTheFingerprintOfThePurchaseToReplaceFailsBeforeThePlayStoreIsOpened(string shape)
        {
            var replace = Replacing("old-sub", "DEFERRED");
            if (shape == "missing") replace.Remove("tokenHashes");
            else if (shape == "empty") replace["tokenHashes"] = new JArray();
            else replace["tokenHashes"] = new JArray(7);
            var native = new FakeNative().Answer("purchase", "{\"kind\":\"cancelled\"}");
            var result = await new GooglePlayBridge(native).PurchaseAsync(Sku("sub", true, Offer("yearly", null), replace), Token);
            Assert.AreEqual(StorePurchaseKind.Failed, result.Kind);
            Assert.AreEqual(0, native.Calls.Count, "nothing was opened");
        }

        [Test]
        public async Task AReplacementWithoutAccountTokensTravelsWithAnEmptyListAndNeverClaimsToBeComplete()
        {
            var replace = Replacing("old-sub", "DEFERRED");
            replace.Remove("accountTokens");
            replace.Remove("accountTokensComplete");
            var native = new FakeNative().Answer("purchase", "{\"kind\":\"cancelled\"}");
            await new GooglePlayBridge(native).PurchaseAsync(Sku("sub", true, Offer("yearly", null), replace), Token);
            var spec = JObject.Parse(native.Calls[0].Args[2]);
            Assert.AreEqual(0, ((JArray)spec["replace"]!["accountTokens"]!).Count);
            Assert.IsFalse((bool)spec["replace"]!["accountTokensComplete"]!, "a server that sent no account tokens proves nothing about whose purchase it is");
        }

        [TestCase("subscription_other_account")]
        [TestCase("subscription_other_player")]
        [TestCase("subscription_not_known_yet")]
        public async Task EachReasonAReplacementFindsNothingKeepsItsCode(string code)
        {
            var native = new FakeNative().Answer("purchase", "{\"kind\":\"failed\",\"reason\":\"plain words\",\"code\":\"" + code + "\"}");
            var result = await new GooglePlayBridge(native).PurchaseAsync(Sku("sub", true, Offer("yearly", null), Replacing("old-sub", "DEFERRED")), Token);
            Assert.AreEqual(StorePurchaseKind.Failed, result.Kind);
            Assert.AreEqual(code, result.Code);
        }

        [Test]
        public async Task AFailureTheHelperNamesByCodeKeepsItsCodeAndItsPlainWords()
        {
            var native = new FakeNative().Answer("purchase", "{\"kind\":\"failed\",\"reason\":\"This subscription was bought with another Google account on this device.\",\"code\":\"subscription_other_account\"}");
            var result = await new GooglePlayBridge(native).PurchaseAsync(Sku("sub", true, Offer("yearly", null), Replacing("old-sub", "DEFERRED")), Token);
            Assert.AreEqual(StorePurchaseKind.Failed, result.Kind);
            Assert.AreEqual("subscription_other_account", result.Code);
            Assert.AreEqual("This subscription was bought with another Google account on this device.", result.Reason);
            // control: a failure without a code has none
            var plain = await new GooglePlayBridge(new FakeNative().Answer("purchase", "{\"kind\":\"failed\",\"reason\":\"x\"}")).PurchaseAsync(Sku("p"), Token);
            Assert.IsNull(plain.Code);
        }

        [Test]
        public async Task TheAppStoreBridgeNeverReadsAnotherStoresExtras()
        {
            var native = new FakeNative().Answer("purchase", "{\"kind\":\"cancelled\"}");
            await new AppStoreBridge(native).PurchaseAsync(Sku("sub", true, Offer("yearly", null), Replacing("old-sub", "NOT_A_MODE")), Token);
            CollectionAssert.AreEqual(new[] { "sub", Token }, native.Calls.Single().Args, "a Play offer or replacement is not the App Store's business and refuses nothing there");
        }
    }
}
