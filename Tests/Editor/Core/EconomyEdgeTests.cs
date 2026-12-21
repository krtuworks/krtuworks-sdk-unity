#nullable enable
using System.Linq;
using Krtuworks.Internal;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>The purchase calls the game can make one by one, and the flow's recoveries that no other test reaches.</summary>
    public partial class EconomyTests
    {
        [Test]
        public async Task ThePurchaseCallsGoToTheirOwnPathsWithTheirOwnBodies_ControlAnotherPurchaseIsNotTouched()
        {
            var rig = new Rig();
            rig.Server.OnPrefix("GET", "/v1/me/economy/purchases/", call =>
            {
                var order = rig.Orders.Values.First(o => (string?)o["id"] == call.Path.Split('/')[5]);
                return FakeServer.Ok(new JObject { ["purchase"] = order.DeepClone() });
            });
            var krtu = await rig.Launch();
            var requestId = Ids.UuidV7();
            var opened = await krtu.Economy.StartPurchaseAsync("season-pass", new string('a', 64), requestId, "de");
            var start = rig.Server.Calls.Last(c => c.Method == "POST" && c.Path == "/v1/me/economy/purchases").Json!;
            Assert.That(((string?)start["language"], (string?)start["requestId"]), Is.EqualTo(("de", requestId)));
            var other = await krtu.Economy.StartPurchaseAsync("cosmetic", new string('c', 64), Ids.UuidV7());

            Assert.That((await krtu.Economy.GetPurchaseAsync(opened.Id)).Id, Is.EqualTo(opened.Id));
            var listed = await krtu.Economy.GetPurchasesAsync(7);
            Assert.That(rig.Server.Calls.Last(c => c.Method == "GET" && c.Path == "/v1/me/economy/purchases").Query["limit"], Is.EqualTo("7"));
            Assert.That(listed.Select(p => p.Id), Is.EquivalentTo(new[] { opened.Id, other.Id }));

            Assert.That((await krtu.Economy.CancelPurchaseAsync(other.Id)).Status, Is.EqualTo("CANCELED"));
            var answered = await krtu.Economy.SendAuthorizationAsync(opened.Id, "1001", true);
            var authorization = rig.Server.Calls.Single(c => c.Path.EndsWith("/authorization")).Json!;
            Assert.That((string?)authorization["steamOrderId"], Is.EqualTo("1001"));
            Assert.That((bool?)authorization["authorized"], Is.True);
            Assert.That(answered.Status, Is.EqualTo("PROCESSING"));
            Assert.That((await krtu.Economy.SyncPurchaseAsync(opened.Id)).Status, Is.EqualTo("COMPLETED"));
            Assert.That((string?)rig.Orders[requestId]["status"], Is.EqualTo("COMPLETED"), "control: the cancel of the other purchase left this one");
            Assert.That(krtu.Economy.PollForMs, Is.EqualTo(60000));
            krtu.Economy.PollForMs = 1234;
            Assert.That(krtu.Economy.PollForMs, Is.EqualTo(1234));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task SteamCouldNotBeAskedAfterALostStart_TheOverlaysAnswerStillSettlesIt_ControlARefusalStopsTheFlow()
        {
            var rig = new Rig { LoseStartAnswers = 1, SyncFailures = 1 };
            var krtu = await rig.Launch();
            var result = await krtu.Economy.PurchaseAsync("season-pass", new string('a', 64));
            Assert.That(result.Outcome, Is.EqualTo("COMPLETED"));
            Assert.That(rig.Server.Count("POST", "/v1/me/economy/purchases"), Is.EqualTo(2), "the same request id found the purchase");
            Assert.That(rig.Steam.Waited, Has.Count.EqualTo(1), "the overlay was waited for after the failed sync");
            Assert.That((await rig.Records()).Count, Is.EqualTo(0));
            await krtu.ShutdownAsync();

            var refused = new Rig { LoseStartAnswers = 1, SyncFailures = 1, SyncFailureStatus = 403 };
            var second = await refused.Launch();
            Assert.That((await Refused(() => second.Economy.PurchaseAsync("season-pass", new string('a', 64)))).Code, Is.EqualTo("upstream_down"));
            Assert.That(refused.Steam.Waited, Is.Empty);
            await second.ShutdownAsync();
        }

        [Test]
        public async Task AProcessingPurchaseIsFollowedThroughASyncThatFailsOnce_ControlOneThatStaysProcessingEndsPending()
        {
            var rig = new Rig();
            var krtu = await rig.Launch();
            krtu.Economy.PollForMs = 10_000;
            rig.Steam.Answer = _ =>
            {
                rig.SyncFailures = 1;
                return Task.FromResult<bool?>(true);
            };
            var result = await krtu.Economy.PurchaseAsync("season-pass", new string('a', 64));
            Assert.That(result.Outcome, Is.EqualTo("COMPLETED"));
            Assert.That(rig.Server.Count("POST", $"/v1/me/economy/purchases/{result.Purchase!.Id}/sync"), Is.EqualTo(2), "the failed sync was asked again");
            await krtu.ShutdownAsync();

            var stuck = new Rig { SyncedTo = "PROCESSING" };
            var waiting = await stuck.Launch();
            waiting.Economy.PollForMs = 6_000;
            var pending = await waiting.Economy.PurchaseAsync("season-pass", new string('a', 64));
            Assert.That(pending.Outcome, Is.EqualTo("PENDING"));
            Assert.That(pending.Purchase!.Status, Is.EqualTo("PROCESSING"));
            Assert.That((await stuck.Records()).Count, Is.EqualTo(1), "an unfinished purchase keeps its record");
            await waiting.ShutdownAsync();
        }

        [Test]
        public async Task AnOlderPurchaseThatCannotBeCanceledStaysAsItIs_TheNewPurchaseIsStillRefusedAndItsRecordGoes()
        {
            var rig = new Rig();
            rig.BeforeStart = _ => new Reply
            {
                Status = 409,
                Json = new JObject { ["error"] = new JObject { ["code"] = "purchase_in_progress", ["message"] = "x" }, ["purchaseId"] = "ord_olderolderolderolde" },
            };
            var krtu = await rig.Launch();
            var err = await Refused(() => krtu.Economy.PurchaseAsync("season-pass", new string('a', 64)));
            Assert.That(err.Code, Is.EqualTo("purchase_in_progress"));
            Assert.That(rig.Server.Count("POST", "/v1/me/economy/purchases/ord_olderolderolderolde/cancel"), Is.EqualTo(1), "the cancel was tried");
            Assert.That((await rig.Records()).Count, Is.EqualTo(0));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ASignOutBetweenTheStartAndItsAnswerKeepsTheRecordForTheNextLaunch()
        {
            var rig = new Rig();
            KrtuworksClient? krtu = null;
            var opened = rig.Server.RouteFor("POST", "/v1/me/economy/purchases");
            rig.Server.OnAsync("POST", "/v1/me/economy/purchases", async call =>
            {
                var reply = await opened(call);
                await krtu!.SignOutAsync();
                return reply;
            });
            krtu = await rig.Launch();
            var err = await Refused(() => krtu.Economy.PurchaseAsync("season-pass", new string('a', 64)));
            Assert.That(err.Code, Is.EqualTo("context_changed").Or.EqualTo("signed_out"));
            Assert.That((await rig.Records()).Count, Is.EqualTo(1), "the request may have reached the server: the record stays");
            await krtu.ShutdownAsync();
        }
    }
}
