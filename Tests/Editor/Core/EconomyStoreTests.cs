#nullable enable
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>What the economy reads from the server's answers and from its own kept records, including a record that cannot be read.</summary>
    public partial class EconomyTests
    {
        const string Owner = "pw_steam_aaaaaaaaaaaa";
        const string EconomyKey = "krtu:buried.test.native:economy:" + Owner;

        [Test]
        public void TheInventoryReadsStacksOwnedAndPendingAbilities_ACountThatIsNotANumberIsZero_AnAnswerWithoutThemIsEmpty()
        {
            var raw = new JObject
            {
                ["enabled"] = true, ["capacity"] = 2,
                ["pending"] = new JArray(new JObject { ["instanceId"] = "i1", ["item"] = "sprint" }, "not an object"),
                ["stacks"] = new JArray(new JObject { ["item"] = "gem", ["count"] = 7 }, new JObject { ["item"] = "coin", ["count"] = "many" }),
                ["owned"] = new JArray(new JObject { ["item"] = "hat", ["scope"] = "app" }, new JObject { ["item"] = "cape" }),
                ["wallets"] = new JArray(new JObject { ["currency"] = "token", ["balance"] = "5" }),
            };
            var inventory = EconomyParse.InventoryOf(raw, false);
            Assert.That(inventory.Pending.Select(p => (p.InstanceId, p.Item)), Is.EqualTo(new[] { ("i1", "sprint") }));
            Assert.That(inventory.Stacks.Select(s => (s.Item, s.Count)), Is.EqualTo(new[] { ("gem", 7L), ("coin", 0L) }));
            Assert.That(inventory.Owned.Select(o => (o.Item, o.Scope)), Is.EqualTo(new[] { ("hat", (string?)"app"), ("cape", null) }));
            var empty = EconomyParse.InventoryOf(new JObject(), false);
            Assert.That(empty.Pending.Count + empty.Stacks.Count + empty.Owned.Count + empty.Wallets.Count + empty.Slots.Count, Is.Zero);
        }

        [Test]
        public void TheCatalogReadsItsItemsAndEveryProductsFields_AMissingPriceIsNull()
        {
            var raw = new JObject
            {
                ["products"] = new JArray(
                    new JObject
                    {
                        ["key"] = "season-pass", ["name"] = "Season pass", ["type"] = "SUBSCRIPTION", ["period"] = "P1M",
                        ["subscription"] = new JObject { ["state"] = "GRACE", ["accessUntil"] = "2027-01-01T00:00:00Z", ["autoRenew"] = true },
                        ["seasonBound"] = true, ["offerId"] = "o1", ["available"] = true,
                        ["price"] = new JObject { ["currency"] = "USD", ["amountMinor"] = 499, ["currencyDecimals"] = 2, ["source"] = "COUNTRY" },
                        ["contents"] = new JArray(new JObject { ["item"] = "gem", ["name"] = "Gem", ["kind"] = "ITEM", ["qty"] = 3 }, new JObject { ["item"] = "token", ["kind"] = "CURRENCY", ["currency"] = "token", ["amount"] = 50 }),
                        ["store"] = new JObject { ["productId"] = "com.x.pass" }, ["storeExtras"] = new JObject { ["a"] = 1 },
                    },
                    new JObject { ["key"] = "bare", ["name"] = "Bare", ["unavailable"] = "region" }),
                ["items"] = new JArray(new JObject { ["key"] = "sprint", ["name"] = "Sprint", ["kind"] = "ABILITY", ["price"] = new JObject { ["currency"] = "token", ["amount"] = 40 } }, new JObject { ["key"] = "free", ["name"] = "Free", ["kind"] = "ABILITY" }),
                ["serverTime"] = "2026-12-10T00:00:00Z",
            };
            var catalog = EconomyParse.CatalogOf(raw);
            var pass = catalog.Products[0];
            Assert.That((pass.Type, pass.Period, pass.SubscriptionState, pass.SubscriptionAccessUntil, pass.SeasonBound, pass.SeasonTrack, pass.StoreProductId), Is.EqualTo(("SUBSCRIPTION", (string?)"P1M", (string?)"GRACE", (string?)"2027-01-01T00:00:00Z", true, (string?)"main", (string?)"com.x.pass")));
            Assert.That(pass.SubscriptionAutoRenew, Is.True);
            Assert.That(catalog.Products[1].SubscriptionAutoRenew, Is.Null, "a product with no subscription has no renewal flag");
            Assert.That(pass.Price!.AmountMinor, Is.EqualTo(499));
            Assert.That(pass.Contents.Select(c => (c.Item, c.Qty, c.Currency, c.Amount)), Is.EqualTo(new[] { ("gem", 3, (string?)null, (long?)null), ("token", 0, (string?)"token", (long?)50) }));
            Assert.That(catalog.Products[1].Price, Is.Null);
            Assert.That((catalog.Products[1].Type, catalog.Products[1].Available, catalog.Products[1].Unavailable), Is.EqualTo(("NON_CONSUMABLE", false, (string?)"region")), "a product that names no type is one bought once");
            Assert.That(catalog.Items.Select(i => (i.Key, i.Price?.Amount)), Is.EqualTo(new[] { ("sprint", (long?)40), ("free", (long?)null) }));
        }

        [Test]
        public async Task AKeptInventoryThatCannotBeReadIsNoCopy_TheNextReadMakesANewOne()
        {
            var rig = new Rig();
            var krtu = await rig.Launch();
            await rig.Store.SetAsync(EconomyKey, "{broken");
            Assert.That(await krtu.Economy.GetKeptInventoryAsync(), Is.Null);
            Assert.That((await krtu.Economy.GetInventoryAsync()).Wallets[0].Balance, Is.EqualTo(Big));
            Assert.That((await krtu.Economy.GetKeptInventoryAsync())!.Stale, Is.True, "control: the new copy is kept");
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task PendingFillsAndRequestsInFlightThatCannotBeReadAreNone_TheFillGoesAndLeavesNothingBehind()
        {
            var rig = new Rig();
            rig.Server.On("POST", "/v1/me/economy/slots/1/fill", _ => FakeServer.Ok(new JObject { ["slot"] = FilledSlot(1, "sprint"), ["wallet"] = new JObject { ["currency"] = "token", ["balance"] = "80" }, ["instanceId"] = "0193a000-0000-7000-8000-000000000001", ["replayed"] = false }));
            var krtu = await rig.Launch();
            await rig.Store.SetAsync($"{EconomyKey}:fills", "[1, 2");
            await rig.Store.SetAsync($"{EconomyKey}:flights", "nonsense");
            var inventory = await krtu.Economy.GetInventoryAsync();
            Assert.That(inventory.Slots.Any(s => s.PendingFill), Is.False);
            var result = await krtu.Economy.FillSlotAsync(1, "sprint");
            Assert.That(result.Wallet!.Balance, Is.EqualTo("80"));
            Assert.That(await rig.Store.GetAsync($"{EconomyKey}:fills"), Is.Null.Or.EqualTo("[]"), "the fill ended: nothing is kept for it");
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task PurchaseRecordsThatCannotBeReadAreNone_TheOldestOfMoreThanFourGoes_ControlTheNewestStay()
        {
            var rig = new Rig();
            await rig.Store.SetAsync($"krtu:buried.test.native:economy:pending:{Owner}", "garbage");
            rig.Steam.Answer = _ => Task.FromResult<bool?>(null);
            var krtu = await rig.Launch();
            for (var i = 0; i < 5; i++) await krtu.Economy.PurchaseAsync("season-pass", new string('a', 64));
            var kept = await rig.Records();
            Assert.That(kept.Count, Is.EqualTo(4), "five unfinished purchases: the four newest are kept");
            Assert.That(kept.Properties().Select(p => (long)p.Value["startedAt"]!).Min(), Is.GreaterThan(rig.Now - 10_000_000), "control: the kept ones are recent");
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ARequestInFlightThatIsOldIsDroppedWhenAnotherStarts_AFreshOneIsMarkedOverlapped()
        {
            var rig = new Rig();
            var krtu = await rig.Launch();
            await krtu.Economy.GetInventoryAsync();
            var fresh = new JObject { ["seq"] = 10, ["at"] = rig.Now, ["overlapped"] = false };
            var old = new JObject { ["seq"] = 9, ["at"] = 0, ["overlapped"] = false };
            await rig.Store.SetAsync($"{EconomyKey}:flights", new JArray(old, fresh).ToString());
            var gate = new TaskCompletionSource<bool>();
            var seen = new TaskCompletionSource<string?>();
            rig.Server.OnAsync("GET", "/v1/me/economy", async _ =>
            {
                seen.TrySetResult(await rig.Store.GetAsync($"{EconomyKey}:flights"));
                await gate.Task;
                return FakeServer.Ok(Rig.Inventory(Big));
            });
            var read = krtu.Economy.GetInventoryAsync();
            var flights = JArray.Parse((await seen.Task)!).OfType<JObject>().ToList();
            Assert.That(flights.Select(f => (long)f["seq"]!), Has.No.Member(9L), "the old one expired");
            Assert.That(flights.Single(f => (long)f["seq"]! == 10)["overlapped"]!.Value<bool>(), Is.True, "the fresh one overlaps the new read");
            Assert.That(flights.Count(f => (bool)f["overlapped"]!), Is.EqualTo(2), "the new read itself knows it overlaps");
            gate.SetResult(true);
            await read;
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AListenerThatThrowsDoesNotBreakTheRead_AFillInAnotherCurrencyAddsItsWalletToTheKeptCopy()
        {
            var rig = new Rig();
            rig.Server.On("POST", "/v1/me/economy/slots/1/fill", _ => FakeServer.Ok(new JObject { ["slot"] = FilledSlot(1, "sprint"), ["wallet"] = new JObject { ["currency"] = "gem", ["balance"] = "9" }, ["instanceId"] = "0193a000-0000-7000-8000-000000000001", ["replayed"] = false }));
            var krtu = await rig.Launch();
            var told = 0;
            krtu.Economy.Changed += _ => told++;
            krtu.Economy.Changed += _ => throw new System.InvalidOperationException("the app's listener broke");
            Assert.That((await krtu.Economy.GetInventoryAsync()).Wallets.Select(w => w.Currency), Is.EqualTo(new[] { "token" }));
            Assert.That(told, Is.EqualTo(1));
            await krtu.Economy.FillSlotAsync(1, "sprint");
            var kept = await krtu.Economy.GetKeptInventoryAsync();
            Assert.That(kept!.Wallets.Select(w => (w.Currency, w.Balance)), Is.EquivalentTo(new[] { ("token", Big), ("gem", "9") }), "the wallet the kept copy did not know is added, the known one stays");
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AListenerThatThrowsDoesNotStopTheOnesAfterIt()
        {
            var rig = new Rig();
            var krtu = await rig.Launch();
            var told = 0;
            krtu.Economy.Changed += _ => throw new System.InvalidOperationException("the app's listener broke");
            krtu.Economy.Changed += _ => told++;
            await krtu.Economy.GetInventoryAsync();
            Assert.That(told, Is.EqualTo(1));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ARequestInFlightWithoutATimeIsDroppedWhenAnotherStarts_ControlAFreshOneStays()
        {
            var rig = new Rig();
            var krtu = await rig.Launch();
            await krtu.Economy.GetInventoryAsync();
            var fresh = new JObject { ["seq"] = 10, ["at"] = rig.Now, ["overlapped"] = false };
            var timeless = new JObject { ["seq"] = 9, ["overlapped"] = false };
            await rig.Store.SetAsync($"{EconomyKey}:flights", new JArray(timeless, fresh).ToString());
            var gate = new TaskCompletionSource<bool>();
            var seen = new TaskCompletionSource<string?>();
            rig.Server.OnAsync("GET", "/v1/me/economy", async _ =>
            {
                seen.TrySetResult(await rig.Store.GetAsync($"{EconomyKey}:flights"));
                await gate.Task;
                return FakeServer.Ok(Rig.Inventory(Big));
            });
            var read = krtu.Economy.GetInventoryAsync();
            var flights = JArray.Parse((await seen.Task)!).OfType<JObject>().ToList();
            Assert.That(flights.Select(f => (long)f["seq"]!), Has.No.Member(9L), "the record without a time is gone");
            Assert.That(flights.Select(f => (long)f["seq"]!), Does.Contain(10L), "control: the fresh one stays");
            gate.SetResult(true);
            await read;
            await krtu.ShutdownAsync();
        }
    }
}
