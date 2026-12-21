#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Mobile
{
    /// <summary>
    /// What every store over a native helper shares: the helper call, the storefront, the product list with its price phases, and the
    /// transaction lists. A paid transaction stays unfinished until <see cref="FinishAsync"/>: the helpers never finish, acknowledge or
    /// consume on their own. A store is one subclass: how it names the products it is asked about, how it opens its purchase, the proof
    /// it sends the server and how its transactions end.
    /// </summary>
    public abstract class NativeStoreBridge : IMobileStoreBridge
    {
        readonly INativeCall native;

        /// <summary>The store's name as the server knows it (`APP_STORE`).</summary>
        protected string Store { get; }

        protected NativeStoreBridge(INativeCall native, string store)
        {
            this.native = native;
            Store = store;
        }

        public abstract bool AppFinishes { get; }

        protected async Task<JObject> Ask(string method, params string[] args) => NativeReply.Parse(await native.InvokeAsync(method, args));

        /// <summary>The proof the server takes for a transaction: the store's own shape of its payload.</summary>
        protected abstract JObject WireOf(string store, string productId, string payload);

        /// <summary>How the helper is asked about one product (a plain id, or the id with what the store needs to price it).</summary>
        protected abstract JToken ProductArgument(StoreSku sku);

        /// <summary>Why the store cannot buy the sku exactly as the server named it, or null; the purchase then fails with that text and the store is not opened.</summary>
        protected virtual string? Refusal(StoreSku sku) => null;

        /// <summary>Opens the store's purchase through the helper; the answer's shape is the helper's `purchase` answer.</summary>
        protected abstract Task<JObject> AskPurchase(StoreSku sku, string accountToken);

        StoreProof ProofOf(JToken json)
        {
            var store = NativeReply.Text(json, "store") ?? Store;
            var productId = NativeReply.Text(json, "productId") ?? "";
            return new StoreProof
            {
                Store = store,
                TransactionId = NativeReply.Text(json, "transactionId") ?? "",
                ProductId = productId,
                Wire = WireOf(store, productId, NativeReply.Text(json, "payload") ?? ""),
            };
        }

        IReadOnlyList<StoreProof> ProofsOf(JObject answer) => (answer["proofs"] as JArray)?.Select(ProofOf).ToList() ?? new List<StoreProof>();

        public async Task<string> StorefrontAsync() => NativeReply.Text(await Ask("storefront"), "country") ?? "";

        public async Task<IReadOnlyList<StoreProduct>> ListProductsAsync(IReadOnlyList<StoreSku> skus)
        {
            var answer = await Ask("listProducts", new JArray(skus.Select(ProductArgument)).ToString(Formatting.None));
            return (answer["products"] as JArray)?.Select(p => new StoreProduct
            {
                Id = NativeReply.Text(p, "id") ?? "",
                Title = NativeReply.Text(p, "title") ?? "",
                LocalizedPrice = NativeReply.Text(p, "localizedPrice") ?? "",
                Currency = NativeReply.Text(p, "currency"),
                PriceMicros = p["priceMicros"]?.Type == JTokenType.Integer ? (long?)p["priceMicros"] : null,
                Phases = PhasesOf(p["phases"]),
            }).ToList() ?? new List<StoreProduct>();
        }

        /// <summary>The offer's phases as the native side spells them; one spelled incompletely drops the whole list, since a partial list would read as a different offer.</summary>
        static IReadOnlyList<StorePricePhase> PhasesOf(JToken? wire)
        {
            var phases = new List<StorePricePhase>();
            if (!(wire is JArray list)) return phases;
            foreach (var item in list)
            {
                var price = NativeReply.Text(item, "localizedPrice");
                var period = NativeReply.Text(item, "period");
                if (price == null || string.IsNullOrEmpty(period) || item["priceMicros"]?.Type != JTokenType.Integer || item["cycles"]?.Type != JTokenType.Integer
                    || item["repeats"]?.Type != JTokenType.Boolean || (int)item["cycles"]! < 0) return System.Array.Empty<StorePricePhase>();
                phases.Add(new StorePricePhase
                {
                    LocalizedPrice = price,
                    Currency = NativeReply.Text(item, "currency"),
                    PriceMicros = (long)item["priceMicros"]!,
                    Period = period!,
                    Cycles = (int)item["cycles"]!,
                    RepeatsUntilCancelled = (bool)item["repeats"]!,
                });
            }
            return phases;
        }

        public async Task<StorePurchase> PurchaseAsync(StoreSku sku, string accountToken)
        {
            var refusal = Refusal(sku);
            if (refusal != null) return new StorePurchase { Reason = refusal };
            var answer = await AskPurchase(sku, accountToken);
            var result = new StorePurchase { Reason = NativeReply.Text(answer, "reason") ?? "", Code = NativeReply.Text(answer, "code") };
            switch (NativeReply.Text(answer, "kind"))
            {
                case "purchased":
                    if (answer["proof"] is JObject proof)
                    {
                        result.Kind = StorePurchaseKind.Purchased;
                        result.Proof = ProofOf(proof);
                    }
                    else result.Reason = "the helper reported a purchase without its transaction";
                    break;
                case "pending": result.Kind = StorePurchaseKind.Pending; break;
                case "cancelled": result.Kind = StorePurchaseKind.Cancelled; break;
            }
            return result;
        }

        public async Task<IReadOnlyList<StoreProof>> ListUnfinishedAsync() => ProofsOf(await Ask("listUnfinished"));

        public async Task<IReadOnlyList<StoreProof>> ListHistoryAsync() => ProofsOf(await Ask("listHistory"));

        public abstract Task FinishAsync(StoreProof proof, ServerGrantReceipt receipt);

        public abstract Task<StoreRefundStatus> BeginRefundRequestAsync(string transactionId);
    }
}
