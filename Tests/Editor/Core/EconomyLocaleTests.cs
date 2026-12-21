#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>Inventory reads in two languages over one store: the money is the newest request's, the season name is in the language of each call.</summary>
    public partial class EconomyTests
    {
        static readonly Dictionary<string, string> SeasonNames = new Dictionary<string, string> { ["en"] = "Winter", ["tr"] = "Kis" };

        /// <summary>The inventory route held until the test lets each answer go: the request is out, the answer is not back.</summary>
        sealed class HeldInventory
        {
            readonly List<(string? Locale, TaskCompletionSource<(string Balance, string Season)> Release)> held = new List<(string?, TaskCompletionSource<(string, string)>)>();

            internal HeldInventory(Rig rig)
            {
                rig.Server.OnAsync("GET", "/v1/me/economy", async call =>
                {
                    var release = new TaskCompletionSource<(string, string)>();
                    string? locale = call.Query.TryGetValue("locale", out var asked) ? asked : null;
                    lock (held) held.Add((locale, release));
                    var (balance, season) = await release.Task;
                    var inventory = Rig.Inventory(balance);
                    inventory["season"] = new JObject { ["key"] = season, ["name"] = $"{SeasonNames[locale ?? "en"]}-{season}", ["startsAt"] = "", ["endsAt"] = "", ["salesOpen"] = true };
                    return FakeServer.Ok(inventory);
                });
            }

            internal async Task Reached(int count)
            {
                for (var i = 0; i < 400; i++)
                {
                    lock (held) if (held.Count >= count) return;
                    await Task.Delay(5);
                }
                Assert.Fail("the request did not reach the server");
            }

            /// <summary>Lets the oldest request of <paramref name="locale"/> that is still held go.</summary>
            internal void Release(string locale, string balance, string season = "s1")
            {
                TaskCompletionSource<(string, string)> release;
                lock (held) release = held.First(h => h.Locale == locale && !h.Release.Task.IsCompleted).Release;
                release.SetResult((balance, season));
            }

            /// <summary>Lets the request that reached the server <paramref name="index"/>-th (from 0) go.</summary>
            internal void ReleaseAt(int index, string balance, string season = "s1")
            {
                TaskCompletionSource<(string, string)> release;
                lock (held) release = held[index].Release;
                release.SetResult((balance, season));
            }
        }

        [Test]
        public async Task TwoReadsInTwoLanguagesKeepTheNewerRequestsMoneyAndEachCallsOwnLanguage_BothOrders()
        {
            foreach (var order in new[] { new[] { "en", "tr" }, new[] { "tr", "en" } })
            {
                var rig = new Rig();
                var tr = await rig.Launch("STEAM", "tr");
                var en = await rig.Launch("STEAM", "en");
                var held = new HeldInventory(rig);
                var older = tr.Economy.GetInventoryAsync();
                await held.Reached(1);
                var newer = en.Economy.GetInventoryAsync();
                await held.Reached(2);
                var done = new Dictionary<string, EconomyInventory>();
                foreach (var locale in order)
                {
                    held.Release(locale, locale == "tr" ? "1" : "2");
                    done[locale] = await (locale == "tr" ? older : newer);
                }
                Assert.That(done["en"].Season!.Name, Is.EqualTo("Winter-s1"));
                Assert.That(done["tr"].Season!.Name, Is.EqualTo("Kis-s1"));
                Assert.That(done["en"].Wallets[0].Balance, Is.EqualTo("2"));
                if (order[0] == "en") Assert.That(done["tr"].Wallets[0].Balance, Is.EqualTo("2"), "the older answer is not shown with its own older balance");
                var keptTr = await tr.Economy.GetKeptInventoryAsync();
                Assert.That((keptTr!.Wallets[0].Balance, keptTr.Season!.Name), Is.EqualTo(("2", "Kis-s1")));
                Assert.That((await en.Economy.GetKeptInventoryAsync())!.Season!.Name, Is.EqualTo("Winter-s1"));
                await tr.ShutdownAsync();
                await en.ShutdownAsync();
            }
        }

        [Test]
        public async Task AnOlderAnswerOfTheSameLanguageNeverOverwritesTheNewer()
        {
            var rig = new Rig();
            var a = await rig.Launch("STEAM", "tr");
            var b = await rig.Launch("STEAM", "tr");
            var held = new HeldInventory(rig);
            var first = a.Economy.GetInventoryAsync();
            await held.Reached(1);
            var second = b.Economy.GetInventoryAsync();
            await held.Reached(2);
            held.ReleaseAt(1, "9");
            await second;
            held.ReleaseAt(0, "1");
            Assert.That((await first).Wallets[0].Balance, Is.EqualTo("9"), "the older answer comes back as the newer copy");
            Assert.That((await a.Economy.GetKeptInventoryAsync())!.Wallets[0].Balance, Is.EqualTo("9"));
            Assert.That((await a.Economy.GetKeptInventoryAsync())!.Season!.Name, Is.EqualTo("Kis-s1"));
            await a.ShutdownAsync();
            await b.ShutdownAsync();
        }

        [Test]
        public async Task ACopyReadInOneLanguageShowsALanguageNeverReadAsNoName_ASeasonThatEndedKeepsNoOldName_ControlTheOtherLanguageKeepsItsName()
        {
            var rig = new Rig();
            var en = await rig.Launch("STEAM", "en");
            var tr = await rig.Launch("STEAM", "tr");
            var held = new HeldInventory(rig);
            var read = en.Economy.GetInventoryAsync();
            await held.Reached(1);
            held.Release("en", "5");
            await read;
            Assert.That((await tr.Economy.GetKeptInventoryAsync())!.Season!.Name, Is.EqualTo(""));
            Assert.That((await en.Economy.GetKeptInventoryAsync())!.Season!.Name, Is.EqualTo("Winter-s1"));

            var second = tr.Economy.GetInventoryAsync();
            await held.Reached(2);
            held.Release("tr", "6");
            await second;
            Assert.That((await tr.Economy.GetKeptInventoryAsync())!.Season!.Name, Is.EqualTo("Kis-s1"));
            Assert.That((await en.Economy.GetKeptInventoryAsync())!.Season!.Name, Is.EqualTo("Winter-s1"), "the other language keeps its own name beside the newer money");
            Assert.That((await en.Economy.GetKeptInventoryAsync())!.Wallets[0].Balance, Is.EqualTo("6"));

            // the next season is read in English only: the Turkish name of the ended one is not shown on it
            var third = en.Economy.GetInventoryAsync();
            await held.Reached(3);
            held.Release("en", "7", "s2");
            await third;
            var now = (await tr.Economy.GetKeptInventoryAsync())!;
            Assert.That((now.Season!.Key, now.Season.Name), Is.EqualTo(("s2", "")));
            await en.ShutdownAsync();
            await tr.ShutdownAsync();
        }

        [Test]
        public async Task AnotherPlayerSignedInDoesNotReadTheFirstPlayersCopy()
        {
            var rig = new Rig();
            var krtu = await rig.Launch("STEAM", "tr");
            var held = new HeldInventory(rig);
            var read = krtu.Economy.GetInventoryAsync();
            await held.Reached(1);
            held.Release("tr", "3");
            await read;
            Assert.That((await krtu.Economy.GetKeptInventoryAsync())!.Season!.Name, Is.EqualTo("Kis-s1"));
            await krtu.SignOutAsync();
            Assert.That(await krtu.Economy.GetKeptInventoryAsync(), Is.Null, "no player, no copy shown");
            rig.Subject = "pw_steam_bbbbbbbbbbbb";
            await krtu.SignInAsGuestAsync("2000-01-01", Terms);
            Assert.That(krtu.Player!.Subject, Is.EqualTo("pw_steam_bbbbbbbbbbbb"));
            Assert.That(await krtu.Economy.GetKeptInventoryAsync(), Is.Null, "the first player's copy is not the second's");
            await krtu.ShutdownAsync();
        }
    }
}
