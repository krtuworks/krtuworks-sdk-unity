#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>The player's ordered orders: the list, the choice, the refund consent and the records of the store's refund page.</summary>
    internal sealed class EconomyOrdered
    {
        const string Base = "/v1/me/economy/ordered";
        readonly EconomyCalls calls;

        internal EconomyOrdered(EconomyCalls calls) => this.calls = calls;

        internal static OrderedOrder OrderOf(JObject raw)
        {
            var page = raw["refundPage"] as JObject;
            return new OrderedOrder
            {
                Id = EconomyParse.Text(raw["id"]),
                PurchaseId = EconomyParse.Text(raw["purchaseId"]),
                AppId = EconomyParse.TextOrNull(raw["appId"]),
                Environment = EconomyParse.TextOrNull(raw["environment"]),
                ProductKey = EconomyParse.Text(raw["productKey"]),
                Payment = EconomyParse.Text(raw["payment"]),
                Right = EconomyParse.Text(raw["right"]),
                Preparation = EconomyParse.Text(raw["preparation"]),
                Stage = EconomyParse.TextOrNull(raw["stage"]),
                Publish = EconomyParse.Text(raw["publish"]),
                ReadyOn = EconomyParse.TextOrNull(raw["readyOn"]),
                EstimatedReady = EconomyParse.TextOrNull(raw["estimatedReady"]),
                Choice = EconomyParse.TextOrNull(raw["choice"]),
                Choices = raw["choices"] is JArray choices ? choices.Where(c => c.Type == JTokenType.String).Select(c => (string)c!).ToList() : new List<string>(),
                RefundPage = page == null ? null : new OrderedRefundPage { Way = EconomyParse.Text(page["way"]), PageUrl = EconomyParse.TextOrNull(page["pageUrl"]) },
                RefundConsent = raw["refundConsent"]?.Type == JTokenType.Boolean ? (bool?)raw["refundConsent"] : null,
                RejectReason = EconomyParse.TextOrNull(raw["rejectReason"]),
            };
        }

        static OrderedOrder PreparationOf(JObject? answer) => OrderOf(answer?["preparation"] as JObject ?? new JObject());

        static string Path(string id, string step) => $"{Base}/{Uri.EscapeDataString(id)}/{step}";

        static string OneOf(string what, string[] allowed, string value)
        {
            if (!allowed.Contains(value)) throw new ArgumentException($"{what} is one of {string.Join(", ", allowed)}", what);
            return value;
        }

        internal async Task<IReadOnlyList<OrderedOrder>> ListAsync()
        {
            var answer = await calls.Call(calls.Player(), null, Base);
            return EconomyParse.Items(answer.Json?["orders"]).Select(OrderOf).ToList();
        }

        internal async Task<OrderedChange> ChooseAsync(string id, string choice)
        {
            var body = new JObject { ["choice"] = OneOf("choice", OrderedChoices.All, choice) };
            return ChangeOf(await calls.Call(calls.Player(), null, Path(id, "choice"), "POST", body));
        }

        internal async Task<OrderedChange> SetRefundConsentAsync(string id, bool consent) =>
            ChangeOf(await calls.Call(calls.Player(), null, Path(id, "refund-consent"), "POST", new JObject { ["consent"] = consent }));

        internal async Task<OrderedOrder> ReportRefundPageAsync(string id, string eventName)
        {
            var body = new JObject { ["event"] = OneOf("eventName", RefundPageEvents.All, eventName) };
            return PreparationOf((await calls.Call(calls.Player(), null, Path(id, "refund-page"), "POST", body)).Json);
        }

        static OrderedChange ChangeOf(Answer answer) => new OrderedChange { Changed = (bool?)answer.Json?["changed"] == true, Order = PreparationOf(answer.Json) };
    }
}
