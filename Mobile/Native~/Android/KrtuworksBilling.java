package com.krtuworks.sdk.mobile;

import android.app.Activity;
import android.os.SystemClock;

import com.android.billingclient.api.BillingClient;
import com.android.billingclient.api.BillingClientStateListener;
import com.android.billingclient.api.BillingFlowParams;
import com.android.billingclient.api.BillingResult;
import com.android.billingclient.api.GetBillingConfigParams;
import com.android.billingclient.api.PendingPurchasesParams;
import com.android.billingclient.api.ProductDetails;
import com.android.billingclient.api.Purchase;
import com.android.billingclient.api.QueryProductDetailsParams;
import com.android.billingclient.api.QueryPurchasesParams;
import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

import java.util.ArrayList;
import java.util.List;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;

/**
 * Google Play Billing for the Krtuworks SDK. Every method blocks the calling
 * thread and answers JSON text. A one-time product is never consumed and never acknowledged here: the
 * server acknowledges a purchase it has granted, so a purchase Play still shows as not acknowledged is one the server
 * has not granted yet.
 */
public final class KrtuworksBilling {
    private static final long CONNECT_SECONDS = 20;
    private static final long CALL_SECONDS = 30;
    /** The player may take a long time in the sheet or on a parent's approval; past it the purchase arrives through listUnfinished. */
    private static final long PURCHASE_SECONDS = 900;

    /** The replaced subscription is not on this device's Play account (another Google account bought it). */
    private static final String SUBSCRIPTION_OTHER_ACCOUNT = "subscription_other_account";
    /** The replaced subscription's product is on this device's Play account but belongs to another Krtuworks account. */
    private static final String SUBSCRIPTION_OTHER_PLAYER = "subscription_other_player";
    /** The device holds this account's purchase of the replaced product but the server has not read its token yet: try again shortly. */
    private static final String SUBSCRIPTION_NOT_KNOWN_YET = "subscription_not_known_yet";

    private static final Object LOCK = new Object();
    private static BillingClient client;
    /** The connection attempt in flight, shared by every caller that arrives while it runs; null when none is. */
    private static Connecting connecting;
    /** The one purchase this process runs at a time; its answer comes through the purchases listener. */
    private static final KrtuPurchaseGate GATE = new KrtuPurchaseGate(SystemClock::elapsedRealtime, (PURCHASE_SECONDS + CALL_SECONDS * 2) * 1000);

    private KrtuworksBilling() {}

    private static final class Connecting {
        final CountDownLatch done = new CountDownLatch(1);
        volatile boolean ok;
    }

    private static String error(String message) {
        try {
            return new JSONObject().put("error", message).toString();
        } catch (Exception impossible) {
            return "{\"error\":\"store_unavailable\"}";
        }
    }

    /** A connected client, or null (within the connect wait). A caller that arrives while an attempt runs waits for that attempt: Play refuses a second connection call. */
    private static BillingClient ready() {
        final Connecting attempt;
        boolean starter = false;
        BillingClient billing;
        synchronized (LOCK) {
            if (client != null && client.isReady()) return client;
            if (client == null) {
                client = BillingClient.newBuilder(KrtuActivity.get().getApplicationContext())
                        .setListener((result, purchases) -> onPurchases(result, purchases))
                        .enablePendingPurchases(PendingPurchasesParams.newBuilder().enableOneTimeProducts().build())
                        .build();
            }
            billing = client;
            if (connecting == null) {
                connecting = new Connecting();
                starter = true;
            }
            attempt = connecting;
        }
        if (starter) {
            billing.startConnection(new BillingClientStateListener() {
                @Override
                public void onBillingSetupFinished(BillingResult result) {
                    attempt.ok = result.getResponseCode() == BillingClient.BillingResponseCode.OK;
                    finish(attempt);
                }

                @Override
                public void onBillingServiceDisconnected() {
                    finish(attempt);
                }
            });
        }
        try {
            if (!attempt.done.await(CONNECT_SECONDS, TimeUnit.SECONDS)) {
                synchronized (LOCK) {
                    if (connecting == attempt) connecting = null;
                }
                return null;
            }
        } catch (InterruptedException interrupted) {
            Thread.currentThread().interrupt();
            return null;
        }
        synchronized (LOCK) {
            return attempt.ok && client.isReady() ? client : null;
        }
    }

    private static void finish(Connecting attempt) {
        synchronized (LOCK) {
            if (connecting == attempt) connecting = null;
        }
        attempt.done.countDown();
    }

    private static JSONObject proofOf(Purchase purchase) throws Exception {
        String orderId = purchase.getOrderId();
        String productId = purchase.getProducts().isEmpty() ? "" : purchase.getProducts().get(0);
        return new JSONObject()
                .put("store", "GOOGLE_PLAY")
                .put("transactionId", orderId != null ? orderId : purchase.getPurchaseToken())
                .put("productId", productId)
                .put("payload", purchase.getPurchaseToken());
    }

    /** The store's country (Play's alpha-2 code), or empty. */
    public static String storefront() {
        BillingClient billing = ready();
        if (billing == null) return error("store_unavailable");
        final CountDownLatch done = new CountDownLatch(1);
        final String[] country = {""};
        billing.getBillingConfigAsync(GetBillingConfigParams.newBuilder().build(), (result, config) -> {
            if (result.getResponseCode() == BillingClient.BillingResponseCode.OK && config != null) country[0] = config.getCountryCode();
            done.countDown();
        });
        try {
            done.await(CALL_SECONDS, TimeUnit.SECONDS);
            return new JSONObject().put("country", country[0]).toString();
        } catch (Exception failed) {
            return error("store_unavailable");
        }
    }

    /** What Play said about a result, for the log text of a failure: the response code, the sub-response code when there is one, and the debug message. */
    private static String describe(BillingResult result) {
        int sub = result.getOnPurchasesUpdatedSubResponseCode();
        String subText = sub == BillingClient.OnPurchasesUpdatedSubResponseCode.NO_APPLICABLE_SUB_RESPONSE_CODE ? "" : " (sub-response " + sub + ")";
        return "billing response " + result.getResponseCode() + subText + ": " + result.getDebugMessage();
    }

    /**
     * Play takes one product type per query: the products are asked in one query per type. `wanted` is a JSON array of `{id, type}`, type `INAPP` or `SUBS`.
     * A product Play could not fetch (the result's unfetched list) is not in the answer: it is not available.
     */
    private static List<ProductDetails> details(BillingClient billing, JSONArray wanted) throws Exception {
        List<ProductDetails> found = new ArrayList<>();
        for (String type : new String[] {BillingClient.ProductType.INAPP, BillingClient.ProductType.SUBS}) {
            List<QueryProductDetailsParams.Product> products = new ArrayList<>();
            for (int i = 0; i < wanted.length(); i++) {
                JSONObject entry = wanted.getJSONObject(i);
                if (!type.equals(entry.getString("type"))) continue;
                products.add(QueryProductDetailsParams.Product.newBuilder().setProductId(entry.getString("id")).setProductType(type).build());
            }
            if (products.isEmpty()) continue;
            final CountDownLatch done = new CountDownLatch(1);
            final List<ProductDetails> answered = new ArrayList<>();
            billing.queryProductDetailsAsync(QueryProductDetailsParams.newBuilder().setProductList(products).build(), (result, fetched) -> {
                if (result.getResponseCode() == BillingClient.BillingResponseCode.OK && fetched != null) answered.addAll(fetched.getProductDetailsList());
                done.countDown();
            });
            done.await(CALL_SECONDS, TimeUnit.SECONDS);
            found.addAll(answered);
        }
        return found;
    }

    /** The subscription offer with this base plan and offer id (null offer id = the base plan's own offer, the one without an id), or null. */
    private static ProductDetails.SubscriptionOfferDetails offerOf(ProductDetails product, String basePlanId, String offerId) {
        List<ProductDetails.SubscriptionOfferDetails> offers = product.getSubscriptionOfferDetails();
        if (offers == null) return null;
        for (ProductDetails.SubscriptionOfferDetails offer : offers) {
            if (!basePlanId.equals(offer.getBasePlanId())) continue;
            String id = offer.getOfferId();
            if (offerId == null ? id == null : offerId.equals(id)) return offer;
        }
        return null;
    }

    /** The offer of a wanted entry as a nullable pair: `offerId` is JSON null for the base plan's own offer. */
    private static String offerIdOf(JSONObject entry) {
        return entry.isNull("offerId") ? null : entry.optString("offerId", null);
    }

    /** The price phases of one subscription offer in the order Play applies them (the last is the recurring price): the offer the purchase opens with, so what is shown is what is charged. */
    private static JSONArray phasesOf(List<ProductDetails.PricingPhase> phases) throws JSONException {
        JSONArray out = new JSONArray();
        for (ProductDetails.PricingPhase phase : phases) {
            int mode = phase.getRecurrenceMode();
            out.put(new JSONObject()
                    .put("localizedPrice", phase.getFormattedPrice())
                    .put("currency", phase.getPriceCurrencyCode())
                    .put("priceMicros", phase.getPriceAmountMicros())
                    .put("period", phase.getBillingPeriod())
                    .put("cycles", mode == ProductDetails.RecurrenceMode.FINITE_RECURRING ? phase.getBillingCycleCount() : mode == ProductDetails.RecurrenceMode.NON_RECURRING ? 1 : 0)
                    .put("repeats", mode == ProductDetails.RecurrenceMode.INFINITE_RECURRING));
        }
        return out;
    }

    /** `productsJson` is a JSON array of `{id, type}`; a subscription also names its `basePlanId` and `offerId` (null = the base plan's own offer), and its price is that offer's recurring price with the offer's `phases` beside it. */
    public static String listProducts(String productsJson) {
        BillingClient billing = ready();
        if (billing == null) return error("store_unavailable");
        try {
            JSONArray wanted = new JSONArray(productsJson);
            JSONArray out = new JSONArray();
            for (ProductDetails product : details(billing, wanted)) {
                JSONObject entry = null;
                for (int i = 0; i < wanted.length(); i++) {
                    if (product.getProductId().equals(wanted.getJSONObject(i).getString("id"))) entry = wanted.getJSONObject(i);
                }
                if (entry == null) continue;
                String price;
                String currency;
                long micros;
                JSONArray phasesJson = null;
                if (BillingClient.ProductType.SUBS.equals(entry.getString("type"))) {
                    if (!entry.has("basePlanId")) continue;
                    ProductDetails.SubscriptionOfferDetails offer = offerOf(product, entry.getString("basePlanId"), offerIdOf(entry));
                    if (offer == null) continue;
                    List<ProductDetails.PricingPhase> phases = offer.getPricingPhases().getPricingPhaseList();
                    if (phases.isEmpty()) continue;
                    ProductDetails.PricingPhase recurring = phases.get(phases.size() - 1);
                    price = recurring.getFormattedPrice();
                    currency = recurring.getPriceCurrencyCode();
                    micros = recurring.getPriceAmountMicros();
                    phasesJson = phasesOf(phases);
                } else {
                    ProductDetails.OneTimePurchaseOfferDetails offer = product.getOneTimePurchaseOfferDetails();
                    if (offer == null) continue;
                    price = offer.getFormattedPrice();
                    currency = offer.getPriceCurrencyCode();
                    micros = offer.getPriceAmountMicros();
                }
                JSONObject listed = new JSONObject()
                        .put("id", product.getProductId())
                        .put("title", product.getTitle())
                        .put("localizedPrice", price)
                        .put("currency", currency)
                        .put("priceMicros", micros);
                if (phasesJson != null) listed.put("phases", phasesJson);
                out.put(listed);
            }
            return new JSONObject().put("products", out).toString();
        } catch (Exception failed) {
            return error("store_unavailable");
        }
    }

    /** The purchase of `productId` made with the account token of this attempt, or null: one of another attempt is never this one's. */
    private static Purchase purchaseOf(List<Purchase> purchases, String productId, String accountToken) {
        for (Purchase purchase : purchases) {
            KrtuPurchaseGate.Reported seen = reported(purchase);
            if (seen.products.contains(productId) && accountToken != null && accountToken.equals(seen.accountToken)) return purchase;
        }
        return null;
    }

    private static boolean holds(List<Purchase> purchases, String productId) {
        for (Purchase purchase : purchases) {
            if (purchase.getProducts().contains(productId)) return true;
        }
        return false;
    }

    /** Owned and not acknowledged with this attempt's token = paid earlier and not granted yet: that transaction is the answer; another order's unfinished purchase is left to the sweep. */
    private static String alreadyOwned(BillingClient billing, String productId, String accountToken) throws Exception {
        List<Purchase> unfinished = owned(billing, true);
        Purchase mine = purchaseOf(unfinished, productId, accountToken);
        if (mine != null) return new JSONObject().put("kind", "purchased").put("proof", proofOf(mine)).toString();
        if (holds(unfinished, productId)) return failure("another purchase of this product is still unfinished");
        return failure("already owned and granted");
    }

    /** What Play holds for this attempt's purchase after an answer that did not name it: its unacknowledged purchase is the answer, and pending when it holds none (the purchase shows later through listUnfinished). */
    private static String found(BillingClient billing, String productId, String accountToken) throws Exception {
        Purchase mine = purchaseOf(owned(billing, true), productId, accountToken);
        if (mine != null) return new JSONObject().put("kind", "purchased").put("proof", proofOf(mine)).toString();
        return pending();
    }

    private static KrtuPurchaseGate.Reply replyOf(int code) {
        if (code == BillingClient.BillingResponseCode.OK) return KrtuPurchaseGate.Reply.OK;
        if (code == BillingClient.BillingResponseCode.ITEM_ALREADY_OWNED) return KrtuPurchaseGate.Reply.ITEM_ALREADY_OWNED;
        if (code == BillingClient.BillingResponseCode.USER_CANCELED) return KrtuPurchaseGate.Reply.USER_CANCELED;
        return KrtuPurchaseGate.Reply.OTHER;
    }

    private static KrtuPurchaseGate.Reported reported(Purchase purchase) {
        com.android.billingclient.api.AccountIdentifiers account = purchase.getAccountIdentifiers();
        int state = purchase.getPurchaseState();
        return new KrtuPurchaseGate.Reported(
                purchase.getProducts(),
                account == null ? null : account.getObfuscatedAccountId(),
                state == Purchase.PurchaseState.PURCHASED ? KrtuPurchaseGate.PurchaseState.PURCHASED
                        : state == Purchase.PurchaseState.PENDING ? KrtuPurchaseGate.PurchaseState.PENDING : KrtuPurchaseGate.PurchaseState.OTHER);
    }

    /** What Play reports when a purchase ends: the gate says which open attempt it ends, if any. */
    private static void onPurchases(BillingResult result, List<Purchase> purchases) {
        List<Purchase> list = purchases == null ? new ArrayList<Purchase>() : purchases;
        List<KrtuPurchaseGate.Reported> seen = new ArrayList<>();
        for (Purchase purchase : list) seen.add(reported(purchase));
        KrtuPurchaseGate.Heard heard = GATE.hear(replyOf(result.getResponseCode()), seen);
        if (heard == null) return;
        KrtuPurchaseGate.Decision decision = heard.decision;
        String answer;
        try {
            JSONObject json = new JSONObject();
            switch (decision.verdict) {
                case PURCHASED: json.put("kind", "purchased").put("proof", proofOf(list.get(decision.index))); break;
                case PENDING: json.put("kind", "pending"); break;
                case CANCELLED: json.put("kind", "cancelled"); break;
                case FAILED: json.put("kind", "failed").put("reason", decision.index >= 0 ? "unspecified purchase state" : describe(result)); break;
                default: json = null;
            }
            answer = json == null ? null : json.toString();
        } catch (Exception failed) {
            answer = error("store_unavailable");
        }
        heard.attempt.settle(decision, answer);
    }

    /**
     * Opens the purchase sheet; `accountToken` goes to Play as the obfuscated account id. `specJson` is `{type: INAPP}` or
     * `{type: SUBS, basePlanId, offerId}`: a subscription opens with the token of exactly that offer (null `offerId` = the base
     * plan's own offer) and fails when Play has no such offer; no other offer is substituted. A subscription spec may also carry
     * `replace: {productId, mode, tokenHashes, accountTokens, accountTokensComplete}` (`CHARGE_FULL_PRICE` or `DEFERRED`): the purchase then replaces
     * the player's own subscription of that product, the one whose purchase token has one of the sha256 `tokenHashes`. When this device's Play account holds
     * no such purchase the sheet is not opened (never a second subscription, never another account's purchase of the product) and the answer is a `failed`
     * with a `code` that says which of three cases it is: `subscription_other_account` (no purchase of the product at all: another Google account bought it),
     * `subscription_other_player` (a purchase of the product that names an account token which is none of `accountTokens`, which is complete: another account of the game
     * bought it) or `subscription_not_known_yet` (a purchase that may be this account's, whose token the server has not read yet, or that names no account token: try again shortly).
     * A deferred replacement ends as `pending`: Play answers it with no purchase, the new one appears at the renewal.
     * One purchase runs at a time in the process: another call meanwhile fails at once. The answer is `failed` only when the sheet is
     * known not to have opened; while it may still open or be open the answer is `pending` and the order record stays.
     */
    public static String purchase(final String productId, final String accountToken, final String specJson) {
        final BillingClient billing = ready();
        if (billing == null) return error("store_unavailable");
        final KrtuPurchaseGate.Attempt mine = GATE.begin(productId, accountToken);
        if (mine == null) return failure("purchase_busy");
        String answer;
        try {
            answer = run(billing, mine, productId, accountToken, specJson);
        } catch (InterruptedException interrupted) {
            Thread.currentThread().interrupt();
            answer = error("store_unavailable");
        } catch (Exception failed) {
            answer = error("store_unavailable");
        }
        return GATE.leave(mine) ? pending() : answer;
    }

    private static String pending() {
        return "{\"kind\":\"pending\"}";
    }

    /** A refusal the game can act on: `code` names it, `text` is plain words for the player. */
    private static String refusal(String code, String text) {
        try {
            return new JSONObject().put("kind", "failed").put("reason", text).put("code", code).toString();
        } catch (Exception impossible) {
            return "{\"kind\":\"failed\"}";
        }
    }

    private static String failure(String reason) {
        try {
            return new JSONObject().put("kind", "failed").put("reason", reason).toString();
        } catch (Exception impossible) {
            return "{\"kind\":\"failed\"}";
        }
    }

    private static String run(final BillingClient billing, final KrtuPurchaseGate.Attempt mine, String productId, String accountToken, String specJson) throws Exception {
        JSONObject spec = new JSONObject(specJson);
        String type = spec.getString("type");
        List<ProductDetails> found = details(billing, new JSONArray().put(new JSONObject().put("id", productId).put("type", type)));
        if (found.isEmpty()) return failure("product not found in Play");
        BillingFlowParams.ProductDetailsParams.Builder item = BillingFlowParams.ProductDetailsParams.newBuilder().setProductDetails(found.get(0));
        if (BillingClient.ProductType.SUBS.equals(type)) {
            ProductDetails.SubscriptionOfferDetails offer = offerOf(found.get(0), spec.getString("basePlanId"), offerIdOf(spec));
            if (offer == null) return failure("subscription_offer_not_found");
            item.setOfferToken(offer.getOfferToken());
        }
        BillingFlowParams.SubscriptionUpdateParams update = null;
        if (spec.has("replace") && !spec.isNull("replace")) {
            if (!BillingClient.ProductType.SUBS.equals(type)) return failure("replacement_needs_subscription");
            JSONObject replace = spec.getJSONObject("replace");
            int mode = replacementModeOf(replace.optString("mode", ""));
            if (mode == 0) return failure("unknown_replacement_mode");
            String oldProductId = replace.getString("productId");
            JSONArray fingerprintList = replace.optJSONArray("tokenHashes");
            if (fingerprintList == null || fingerprintList.length() == 0) return failure("replacement_names_no_purchase");
            List<String> fingerprints = strings(fingerprintList);
            List<String> accountTokens = strings(replace.optJSONArray("accountTokens"));
            List<Purchase> holding = owned(billing, false);
            List<KrtuPurchaseGate.Held> held = new ArrayList<>();
            for (Purchase purchase : holding) held.add(new KrtuPurchaseGate.Held(purchase.getProducts(), purchase.getPurchaseToken(), reported(purchase).accountToken));
            KrtuPurchaseGate.ReplacedFound located = KrtuPurchaseGate.findReplaced(held, oldProductId, fingerprints, accountTokens, replace.optBoolean("accountTokensComplete", false));
            if (located.kind == KrtuPurchaseGate.Replaced.OTHER_GOOGLE_ACCOUNT) return refusal(SUBSCRIPTION_OTHER_ACCOUNT, "This subscription was bought with another Google account.");
            if (located.kind == KrtuPurchaseGate.Replaced.OTHER_PLAYER) return refusal(SUBSCRIPTION_OTHER_PLAYER, "This Google account holds this subscription for another account of this game.");
            if (located.kind == KrtuPurchaseGate.Replaced.NOT_KNOWN_YET) return refusal(SUBSCRIPTION_NOT_KNOWN_YET, "Your subscription is not confirmed yet. Try again in a moment.");
            Purchase old = holding.get(located.index);
            item.setSubscriptionProductReplacementParams(BillingFlowParams.ProductDetailsParams.SubscriptionProductReplacementParams.newBuilder()
                    .setOldProductId(oldProductId)
                    .setReplacementMode(mode)
                    .build());
            update = BillingFlowParams.SubscriptionUpdateParams.newBuilder().setOldPurchaseToken(old.getPurchaseToken()).build();
            if (mode == BillingFlowParams.ProductDetailsParams.SubscriptionProductReplacementParams.ReplacementMode.DEFERRED) mine.deferred();
        }
        BillingFlowParams.Builder flowBuilder = BillingFlowParams.newBuilder()
                .setProductDetailsParamsList(java.util.Collections.singletonList(item.build()))
                .setObfuscatedAccountId(accountToken);
        if (update != null) flowBuilder.setSubscriptionUpdateParams(update);
        final BillingFlowParams flow = flowBuilder.build();
        final Activity activity = KrtuActivity.get();
        final BillingResult[] launched = new BillingResult[1];
        final CountDownLatch shown = new CountDownLatch(1);
        activity.runOnUiThread(() -> {
            // The wait may have run out while this task queued: an attempt that is no longer the one wanted opens nothing.
            if (!mine.claim()) return;
            try {
                launched[0] = billing.launchBillingFlow(activity, flow);
            } finally {
                mine.launchEnded(launched[0] != null && launched[0].getResponseCode() == BillingClient.BillingResponseCode.OK);
                shown.countDown();
            }
        });
        if (!shown.await(CALL_SECONDS, TimeUnit.SECONDS)) {
            return mine.abandonLaunch() == KrtuPurchaseGate.Left.NEVER_OPENED ? failure("the purchase sheet did not open") : pending();
        }
        if (launched[0] == null) return failure("the purchase sheet did not open");
        int code = launched[0].getResponseCode();
        if (code == BillingClient.BillingResponseCode.ITEM_ALREADY_OWNED) return alreadyOwned(billing, productId, accountToken);
        if (code != BillingClient.BillingResponseCode.OK) return failure(describe(launched[0]));
        if (!mine.await(PURCHASE_SECONDS)) return pending();
        KrtuPurchaseGate.Decision decision = mine.decision();
        if (decision.verdict == KrtuPurchaseGate.Verdict.ALREADY_OWNED) return alreadyOwned(billing, productId, accountToken);
        return decision.verdict == KrtuPurchaseGate.Verdict.LOOKUP ? found(billing, productId, accountToken) : mine.answer();
    }

    /** The replacement mode Play takes for a mode name, or 0 for a name this SDK does not know. */
    private static int replacementModeOf(String name) {
        if ("CHARGE_FULL_PRICE".equals(name)) return BillingFlowParams.ProductDetailsParams.SubscriptionProductReplacementParams.ReplacementMode.CHARGE_FULL_PRICE;
        if ("DEFERRED".equals(name)) return BillingFlowParams.ProductDetailsParams.SubscriptionProductReplacementParams.ReplacementMode.DEFERRED;
        return 0;
    }

    private static List<String> strings(JSONArray array) throws Exception {
        List<String> out = new ArrayList<>();
        if (array == null) return out;
        for (int i = 0; i < array.length(); i++) out.add(array.getString(i));
        return out;
    }

    /** The purchases of both product types: a subscription's token is found after the app restarted the same way a one-time purchase is. */
    private static List<Purchase> owned(BillingClient billing, boolean onlyUnacknowledged) throws Exception {
        final List<Purchase> found = new ArrayList<>();
        for (String type : new String[] {BillingClient.ProductType.INAPP, BillingClient.ProductType.SUBS}) {
            final CountDownLatch done = new CountDownLatch(1);
            billing.queryPurchasesAsync(QueryPurchasesParams.newBuilder().setProductType(type).build(), (result, purchases) -> {
                if (result.getResponseCode() == BillingClient.BillingResponseCode.OK && purchases != null) {
                    for (Purchase purchase : purchases) {
                        if (purchase.getPurchaseState() != Purchase.PurchaseState.PURCHASED) continue;
                        if (onlyUnacknowledged && purchase.isAcknowledged()) continue;
                        found.add(purchase);
                    }
                }
                done.countDown();
            });
            if (!done.await(CALL_SECONDS, TimeUnit.SECONDS)) throw new IllegalStateException("billing query timed out");
        }
        return found;
    }

    private static String proofs(boolean onlyUnacknowledged) {
        BillingClient billing = ready();
        if (billing == null) return error("store_unavailable");
        try {
            JSONArray out = new JSONArray();
            for (Purchase purchase : owned(billing, onlyUnacknowledged)) out.put(proofOf(purchase));
            return new JSONObject().put("proofs", out).toString();
        } catch (Exception failed) {
            return error("store_unavailable");
        }
    }

    /** Paid purchases the server has not acknowledged (Play lists a purchase as acknowledged once the server did). */
    public static String listUnfinished() {
        return proofs(true);
    }

    /** Every purchase the player owns, acknowledged or not. */
    public static String listHistory() {
        return proofs(false);
    }
}
