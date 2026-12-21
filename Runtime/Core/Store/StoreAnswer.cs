#nullable enable
using Newtonsoft.Json.Linq;

namespace Krtuworks.Internal
{
    /// <summary>What the server's answer to a proof or a sync says: the purchase, the receipt that lets the store transaction finish, and whether the outcome is recorded for good.</summary>
    internal sealed class StoreAnswer
    {
        internal Purchase Purchase = new Purchase();
        internal string? GrantId;
        /// <summary>The server says the transaction's outcome is recorded for good: the App Store transaction is finished even without a grant.</summary>
        internal bool Finish;

        /// <summary>The server's `finish` flag; a missing or non-boolean field is false.</summary>
        internal static bool FinishFlag(JToken? body) => body?["finish"] is JValue flag && flag.Type == JTokenType.Boolean && (bool)flag;

        internal static string? TextOrNull(JToken? value) => value != null && value.Type == JTokenType.String ? (string?)value : null;

        internal static StoreAnswer From(Answer answer)
        {
            var body = answer.Json ?? new JObject();
            var settled = new StoreAnswer { Purchase = EconomyParse.PurchaseFrom(body["purchase"] as JObject ?? new JObject()) };
            if (settled.Purchase.Duplicate == null && body["duplicate"] is JObject duplicate)
                settled.Purchase.Duplicate = new PurchaseDuplicate { Action = TextOrNull(duplicate["action"]) ?? "", TransactionId = TextOrNull(duplicate["transactionId"]) };
            var grantId = TextOrNull(body["receipt"]?["grantId"]);
            if (!string.IsNullOrEmpty(grantId)) settled.GrantId = grantId;
            settled.Finish = FinishFlag(body);
            return settled;
        }
    }
}
