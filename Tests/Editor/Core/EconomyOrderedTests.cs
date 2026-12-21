#nullable enable
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>The player's ordered orders: the list, the choice, the refund consent and the records of the store's refund page.</summary>
    public partial class EconomyTests
    {
        const string OrderedId = "prp_aaaaaaaaaaaaaaaaaaaa";
        const string OrderedBase = "/v1/me/economy/ordered";

        static JObject OrderedJson(JObject? extra = null)
        {
            var order = new JObject
            {
                ["id"] = OrderedId, ["purchaseId"] = "ord_aaaaaaaaaaaaaaaaaaaa", ["productKey"] = "founder-pack", ["payment"] = "PAID", ["right"] = "VALID",
                ["preparation"] = "PREPARING", ["stage"] = "CHOICE", ["publish"] = "NONE", ["readyOn"] = null, ["estimatedReady"] = "2027-01-10", ["choice"] = null,
                ["choices"] = new JArray("WAIT", "REFUND"), ["refundPage"] = null, ["refundConsent"] = null, ["rejectReason"] = null,
            };
            if (extra != null) order.Merge(extra, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace });
            return order;
        }

        static Reply Refusal(int status, string code, JObject? extra = null)
        {
            var json = new JObject { ["error"] = new JObject { ["code"] = code, ["message"] = code } };
            if (extra != null) json.Merge(extra);
            return new Reply { Status = status, Json = json };
        }

        [Test]
        public async Task TheOrderedListReadsEveryOrderWithItsAxes_AnUnknownValueStaysItsOwnString_ControlAKnownOneReadsTheSameWay()
        {
            var rig = new Rig();
            rig.Server.On("GET", OrderedBase, _ => FakeServer.Ok(new JObject
            {
                ["orders"] = new JArray(
                    OrderedJson(new JObject { ["appId"] = "app_aaaaaaaaaaaaaaaaaaaa", ["environment"] = "TEST", ["refundPage"] = new JObject { ["way"] = "STORE_SCREEN", ["pageUrl"] = null }, ["refundConsent"] = true }),
                    OrderedJson(new JObject { ["id"] = "prp_bbbbbbbbbbbbbbbbbbbb", ["payment"] = "PARTIALLY_REFUNDED", ["stage"] = "EXTENDED", ["choices"] = new JArray("WAIT", "SOMETHING_NEW") })),
            }));
            var krtu = await rig.Launch();
            var orders = await krtu.Economy.GetOrderedOrdersAsync();
            Assert.That(orders, Has.Count.EqualTo(2));
            Assert.That((orders[0].Payment, orders[0].Stage, orders[0].AppId, orders[0].Environment), Is.EqualTo(("PAID", "CHOICE", "app_aaaaaaaaaaaaaaaaaaaa", "TEST")));
            Assert.That((orders[0].RefundPage?.Way, orders[0].RefundPage?.PageUrl, orders[0].RefundConsent), Is.EqualTo(("STORE_SCREEN", (string?)null, (bool?)true)));
            Assert.That(orders[0].Choices, Is.EqualTo(new[] { "WAIT", "REFUND" }));
            Assert.That((orders[1].Payment, orders[1].Stage), Is.EqualTo(("PARTIALLY_REFUNDED", "EXTENDED")));
            Assert.That(orders[1].Choices, Is.EqualTo(new[] { "WAIT", "SOMETHING_NEW" }));
            Assert.That((orders[1].RefundConsent, orders[1].RefundPage, orders[1].AppId), Is.EqualTo(((bool?)null, (OrderedRefundPage?)null, (string?)null)));
            Assert.That(rig.Server.Calls.Single(c => c.Path == OrderedBase).Header("Authorization"), Does.StartWith("Bearer "));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AChoiceIsPosted_TheSameChoiceAgainChangesNothing_ControlAChoiceNotOfferedIsRefusedWithWhatIsOpen()
        {
            var rig = new Rig();
            string? chosen = null;
            rig.Server.On("POST", $"{OrderedBase}/{OrderedId}/choice", call =>
            {
                var choice = (string)call.Json!["choice"]!;
                if (choice == "REFUND") return Refusal(409, "choice_not_offered", new JObject { ["choices"] = new JArray("WAIT") });
                var changed = chosen != choice;
                chosen = choice;
                return FakeServer.Ok(new JObject { ["changed"] = changed, ["preparation"] = OrderedJson(new JObject { ["choice"] = choice, ["choices"] = new JArray("REFUND") }) });
            });
            var krtu = await rig.Launch();
            var first = await krtu.Economy.ChooseOrderedAsync(OrderedId, OrderedChoices.Wait);
            Assert.That((first.Changed, first.Order.Choice), Is.EqualTo((true, "WAIT")));
            Assert.That(first.Order.Choices, Is.EqualTo(new[] { "REFUND" }));
            Assert.That((await krtu.Economy.ChooseOrderedAsync(OrderedId, OrderedChoices.Wait)).Changed, Is.False);
            var refused = await Refused(() => krtu.Economy.ChooseOrderedAsync(OrderedId, OrderedChoices.Refund));
            Assert.That((refused.Code, refused.Status), Is.EqualTo(("choice_not_offered", 409)));
            Assert.That(refused.Details["choices"]!.Select(c => (string?)c), Is.EqualTo(new[] { "WAIT" }));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AChoiceTheSdkDoesNotKnowIsNotSent_ControlEveryKnownChoiceIs_AndAnUnknownOrderIsRefusedNotFound()
        {
            var rig = new Rig();
            rig.Server.OnPrefix("POST", OrderedBase + "/", call => call.Path.Contains("prp_zzzz")
                ? Refusal(404, "preparation_not_found")
                : FakeServer.Ok(new JObject { ["changed"] = true, ["preparation"] = OrderedJson(new JObject { ["choice"] = (string)call.Json!["choice"]! }) }));
            var krtu = await rig.Launch();
            await AsyncAssert.ThrowsAsync<System.ArgumentException>(() => krtu.Economy.ChooseOrderedAsync(OrderedId, "MAYBE"));
            Assert.That(rig.Server.Count("POST", $"{OrderedBase}/{OrderedId}/choice"), Is.EqualTo(0));
            foreach (var choice in OrderedChoices.All) await krtu.Economy.ChooseOrderedAsync(OrderedId, choice);
            Assert.That(rig.Server.Count("POST", $"{OrderedBase}/{OrderedId}/choice"), Is.EqualTo(OrderedChoices.All.Length));
            Assert.That((await Refused(() => krtu.Economy.ChooseOrderedAsync("prp_zzzzzzzzzzzzzzzzzzzz", OrderedChoices.Wait))).Code, Is.EqualTo("preparation_not_found"));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task TheRefundConsentIsPostedAsABoolean_AStoreThatDoesNotAskIsRefused_ControlTheOtherOrderIsAnswered()
        {
            var rig = new Rig();
            rig.Server.On("POST", $"{OrderedBase}/{OrderedId}/refund-consent", call => FakeServer.Ok(new JObject
            {
                ["changed"] = true,
                ["preparation"] = OrderedJson(new JObject { ["refundPage"] = new JObject { ["way"] = "STORE_SCREEN", ["pageUrl"] = null }, ["refundConsent"] = call.Json!["consent"] }),
            }));
            rig.Server.On("POST", $"{OrderedBase}/prp_bbbbbbbbbbbbbbbbbbbb/refund-consent", _ => Refusal(409, "consent_not_asked"));
            var krtu = await rig.Launch();
            Assert.That((await krtu.Economy.SetOrderedRefundConsentAsync(OrderedId, true)).Order.RefundConsent, Is.True);
            Assert.That((await krtu.Economy.SetOrderedRefundConsentAsync(OrderedId, false)).Order.RefundConsent, Is.False);
            Assert.That(rig.Server.Calls.Where(c => c.Path.EndsWith("/refund-consent")).Select(c => (bool?)c.Json!["consent"]), Is.EqualTo(new bool?[] { true, false }));
            Assert.That((await Refused(() => krtu.Economy.SetOrderedRefundConsentAsync("prp_bbbbbbbbbbbbbbbbbbbb", true))).Code, Is.EqualTo("consent_not_asked"));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task EveryRefundPageEventIsReported_ACancelWithNoOpenSheetAndAStoreTheServerRefundsAreRefused_ControlOpenedGoesThrough()
        {
            var rig = new Rig();
            var open = false;
            rig.Server.On("POST", $"{OrderedBase}/{OrderedId}/refund-page", call =>
            {
                var eventName = (string)call.Json!["event"]!;
                if (eventName == "OPENED") open = true;
                else if (eventName == "CANCELED" && !open) return Refusal(409, "refund_page_not_open");
                else if (eventName == "CANCELED") open = false;
                return FakeServer.Ok(new JObject { ["preparation"] = OrderedJson(new JObject { ["refundPage"] = new JObject { ["way"] = "STORE_SCREEN", ["pageUrl"] = null } }) });
            });
            rig.Server.On("POST", $"{OrderedBase}/prp_bbbbbbbbbbbbbbbbbbbb/refund-page", _ => Refusal(409, "refund_page_not_used"));
            var krtu = await rig.Launch();
            Assert.That((await Refused(() => krtu.Economy.ReportOrderedRefundPageAsync(OrderedId, RefundPageEvents.Canceled))).Code, Is.EqualTo("refund_page_not_open"));
            var opened = await krtu.Economy.ReportOrderedRefundPageAsync(OrderedId, RefundPageEvents.Opened);
            Assert.That((opened.Id, opened.RefundPage?.Way), Is.EqualTo((OrderedId, "STORE_SCREEN")));
            await krtu.Economy.ReportOrderedRefundPageAsync(OrderedId, RefundPageEvents.Canceled);
            await krtu.Economy.ReportOrderedRefundPageAsync(OrderedId, RefundPageEvents.Submitted);
            Assert.That(rig.Server.Calls.Where(c => c.Path.EndsWith("/refund-page")).Select(c => (string?)c.Json!["event"]), Is.EqualTo(new[] { "CANCELED", "OPENED", "CANCELED", "SUBMITTED" }));
            await AsyncAssert.ThrowsAsync<System.ArgumentException>(() => krtu.Economy.ReportOrderedRefundPageAsync(OrderedId, "CLOSED"));
            Assert.That(rig.Server.Count("POST", $"{OrderedBase}/{OrderedId}/refund-page"), Is.EqualTo(4));
            Assert.That((await Refused(() => krtu.Economy.ReportOrderedRefundPageAsync("prp_bbbbbbbbbbbbbbbbbbbb", RefundPageEvents.Opened))).Code, Is.EqualTo("refund_page_not_used"));
            await krtu.ShutdownAsync();
        }

        [Test]
        public void EveryNamedChoiceAndPageEventIsInItsList_ControlTheListsHoldNothingElse()
        {
            static string[] Named(System.Type type) => type.GetFields().Where(f => f.IsLiteral && f.FieldType == typeof(string)).Select(f => (string)f.GetRawConstantValue()!).OrderBy(v => v).ToArray();
            Assert.That(OrderedChoices.All.OrderBy(v => v), Is.EqualTo(Named(typeof(OrderedChoices))));
            Assert.That(RefundPageEvents.All.OrderBy(v => v), Is.EqualTo(Named(typeof(RefundPageEvents))));
        }
    }
}
