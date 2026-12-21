#nullable enable
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Mobile
{
    /// <summary>
    /// Google Play over Play Billing. The proof is the purchase token; the server acknowledges a purchase it granted, so the app has
    /// nothing to finish and Play has no refund request inside the app. The server's words about a subscription (the base plan and
    /// offer to buy it with, the plan it replaces) are this store's extras of the sku: `{offer, replace}`.
    /// </summary>
    public sealed class GooglePlayBridge : NativeStoreBridge
    {
        public const string StoreName = "GOOGLE_PLAY";
        public const string ChargeFullPrice = "CHARGE_FULL_PRICE";
        public const string Deferred = "DEFERRED";

        public GooglePlayBridge(INativeCall native) : base(native, StoreName)
        {
        }

        public override bool AppFinishes => false;

        protected override JObject WireOf(string store, string productId, string payload) =>
            new JObject { ["store"] = store, ["productId"] = productId, ["purchaseToken"] = payload };

        /// <summary>Play queries each product under its own type and prices a subscription by its offer.</summary>
        protected override JToken ProductArgument(StoreSku sku)
        {
            var entry = Spec(sku, false);
            entry["id"] = sku.Id;
            return entry;
        }

        protected override Task<JObject> AskPurchase(StoreSku sku, string accountToken) =>
            Ask("purchase", sku.Id, accountToken, Spec(sku, true).ToString(Newtonsoft.Json.Formatting.None));

        /// <summary>What Play opens the sheet with: the product type and, for a subscription, the base plan and offer to take the offer token from.</summary>
        static JObject Spec(StoreSku sku, bool forPurchase)
        {
            var offer = sku.Extras?["offer"] as JObject;
            var subscription = sku.Subscription || offer != null;
            var spec = new JObject { ["type"] = subscription ? "SUBS" : "INAPP" };
            if (subscription && offer != null)
            {
                spec["basePlanId"] = NativeReply.Text(offer, "basePlanId") ?? "";
                spec["offerId"] = NativeReply.Text(offer, "offerId");
                if (forPurchase && sku.Extras?["replace"] is JObject replace) spec["replace"] = new JObject
                {
                    ["productId"] = NativeReply.Text(replace, "productId") ?? "",
                    ["mode"] = NativeReply.Text(replace, "mode") ?? "",
                    ["tokenHashes"] = replace["tokenHashes"] ?? new JArray(),
                    ["accountTokens"] = replace["accountTokens"] ?? new JArray(),
                    ["accountTokensComplete"] = (bool?)replace["accountTokensComplete"] ?? false,
                };
            }
            return spec;
        }

        /// <summary>A replacement this bridge cannot do exactly as named is never bought as a plain second subscription.</summary>
        protected override string? Refusal(StoreSku sku)
        {
            if (!(sku.Extras?["replace"] is JObject replace)) return null;
            if (!(sku.Extras?["offer"] is JObject)) return "A replacement names no subscription offer to buy.";
            var productId = NativeReply.Text(replace, "productId") ?? "";
            var mode = NativeReply.Text(replace, "mode") ?? "";
            if (productId.Length == 0) return "A replacement names no subscription to replace.";
            if (mode != ChargeFullPrice && mode != Deferred) return $"Unknown replacement mode {mode}.";
            if (!(replace["tokenHashes"] is JArray hashes) || hashes.Count == 0 || hashes.Any(h => h.Type != JTokenType.String)) return "A replacement names no purchase token of the subscription to replace.";
            return null;
        }

        // The server acknowledges the purchase it granted, and Play then stops listing it as unfinished.
        public override Task FinishAsync(StoreProof proof, ServerGrantReceipt receipt) => Task.CompletedTask;

        // Play has no refund request inside the app: refunds go through the Play Store.
        public override Task<StoreRefundStatus> BeginRefundRequestAsync(string transactionId) => Task.FromResult(StoreRefundStatus.Success);
    }
}
