#nullable enable
using System;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Mobile
{
    /// <summary>
    /// The App Store over StoreKit 2. The proof is the signed transaction (JWS); the app finishes the transaction
    /// (`Transaction.finish`) once the server granted it or recorded its outcome for good.
    /// </summary>
    public sealed class AppStoreBridge : NativeStoreBridge
    {
        public const string StoreName = "APP_STORE";

        public AppStoreBridge(INativeCall native) : base(native, StoreName)
        {
        }

        public override bool AppFinishes => true;

        protected override JObject WireOf(string store, string productId, string payload) => new JObject { ["store"] = StoreName, ["signedTransaction"] = payload };

        // StoreKit finds subscriptions and one-time products itself and takes plain ids.
        protected override JToken ProductArgument(StoreSku sku) => sku.Id;

        protected override Task<JObject> AskPurchase(StoreSku sku, string accountToken) => Ask("purchase", sku.Id, accountToken);

        public override Task FinishAsync(StoreProof proof, ServerGrantReceipt receipt) => Ask("finish", proof.TransactionId);

        public override async Task<StoreRefundStatus> BeginRefundRequestAsync(string transactionId)
        {
            JObject answer;
            try { answer = await Ask("beginRefundRequest", transactionId); }
            // A sheet nobody answered is not a request the store received: it ends like a closed sheet, and the player can open it again.
            catch (KrtuworksException err) when (err.Code == "timeout") { return StoreRefundStatus.Cancelled; }
            // Only an explicit status counts: an answer that says neither is not a request the store received.
            switch (NativeReply.Text(answer, "status"))
            {
                case "success": return StoreRefundStatus.Success;
                case "cancelled": return StoreRefundStatus.Cancelled;
                default: throw new KrtuworksException("refund_unavailable", "The store did not say how the refund request ended.");
            }
        }
    }
}
