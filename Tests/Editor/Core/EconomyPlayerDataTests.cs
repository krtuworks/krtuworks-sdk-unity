#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>What the device keeps for a player goes with the player's account: one client with every kind of data filled in, then the server says the account is gone.</summary>
    public partial class EconomyTests
    {
        const string Client = "krtu:buried.test.native";

        /// <summary>Every key of the store, with its text.</summary>
        static async Task<Dictionary<string, string>> Everything(MemoryStore store)
        {
            var all = new Dictionary<string, string>();
            foreach (var key in await store.KeysAsync("")) all[key] = await store.GetAsync(key) ?? "";
            return all;
        }

        /// <summary>The keys that hold the subject in their name or text (a longer name that begins with it is another subject).</summary>
        static List<string> Holding(Dictionary<string, string> all, string subject)
        {
            var named = new Regex($"(?<![A-Za-z0-9_-]){Regex.Escape(subject)}(?![A-Za-z0-9_-])");
            return all.Where(e => named.IsMatch(e.Key) || named.IsMatch(e.Value)).Select(e => e.Key).OrderBy(k => k, StringComparer.Ordinal).ToList();
        }

        [Test]
        public async Task AnAccountThatIsDeletedLeavesNothingOfItsPlayerOnTheDevice_AnotherPlayersDataStays()
        {
            var rig = new Rig();
            var accepted = new List<JObject>();
            rig.Server.AcceptEvents(accepted);
            rig.Server.ApplyProgress();
            rig.Server.On("POST", "/v1/me/bug-reports", _ => new Reply { Status = 503, Json = new JObject { ["error"] = new JObject { ["code"] = "unavailable", ["message"] = "x" } } });
            rig.Server.OnPrefix("PUT", "/v1/apps/", _ => new Reply { Status = 503, Json = new JObject { ["error"] = new JObject { ["code"] = "unavailable", ["message"] = "x" } } });
            rig.Server.OnPrefix("POST", "/v1/me/economy/slots/", _ => throw new KrtuworksException("network_error", "No answer: the connection dropped"));
            rig.Server.On("PUT", "/v1/me/telemetry-opt-out", _ => FakeServer.Ok(new JObject { ["optedOut"] = true, ["updatedAt"] = Clock.IsoNow() }));
            rig.FastFillWaits = true;
            var krtu = await rig.Launch();
            var player = krtu.Player!.Subject;

            // the other player of this device, whose data must stay (the name begins like the first player's)
            var other = player + "x";
            foreach (var key in new[] { "events", "progress", "economy", "economy:pending", "economy:fills", "announcements", "store:pending", "presence", "entitlements", "crashesFixed", "bugsFixed", "bugs", "crashes" })
                await rig.Store.SetAsync($"{Client}:{key}:{other}", "{\"owner\":\"" + other + "\"}");

            // what this rig does not fill by a call is seeded in the name the owner keeps it under
            foreach (var template in new[] { "presence:{p}", "entitlements:{p}", "levels:{p}", "store:pending:{p}", "crashes:{p}:c1", "crashesFixed:{p}", "bugsFixed:{p}", "announcements:{p}", "announcements:{p}:q:e1", "linkReminder:{p}" })
                await rig.Store.SetAsync($"{Client}:{template.Replace("{p}", player)}", "{}");

            krtu.Track("screen_view", new { screen = "a" });
            await krtu.IncrementStatAsync("kills", 1);
            await krtu.ReportBugAsync(new BugReportInput { Category = "OTHER", Description = "the door" });
            await krtu.SaveFileAsync("save-1", new byte[] { 1 }, null).ContinueWith(_ => { });
            await krtu.SetTelemetryOptOutAsync(true);
            await krtu.Economy.GetInventoryAsync();
            await krtu.Economy.FillSlotAsync(2, "sprint").ContinueWith(_ => { });
            rig.Steam.Answer = _ => Task.FromResult<bool?>(null);
            await krtu.Economy.PurchaseAsync("season-pass", new string('a', 64));

            var before = await Everything(rig.Store);
            var filled = Holding(before, player);
            Assert.That(filled.Count, Is.GreaterThanOrEqualTo(6), "control: the player's data is on the device before the account goes: " + string.Join(", ", filled));

            rig.Server.On("POST", "/v1/events", _ => new Reply { Status = 401, Json = new JObject { ["error"] = new JObject { ["code"] = "account_deleted", ["message"] = "x" } } });
            krtu.Track("screen_view", new { screen = "b" });
            await krtu.OnlineAsync();
            for (var i = 0; i < 400 && krtu.Player != null; i++) await Task.Delay(10);
            Assert.That(krtu.Player, Is.Null);
            await krtu.Economy.Recovery;
            await Task.Delay(300);

            var after = await Everything(rig.Store);
            // What stays: the device's own sign-in key (it is the device's, kept in the secret store, which this test shares with the data; it names the
            // guest it was made for until the device makes its next guest).
            Assert.That(Holding(after, player).Where(k => k != $"{Client}:deviceKey"), Is.Empty, "nothing of the deleted player stays");
            Assert.That(Holding(after, other).Count, Is.EqualTo(Holding(before, other).Count), "control: the other player's data is all there");
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task EveryOwnerOfPlayerDataIsInTheListTheLifecycleWalks_ControlTheListHoldsMoreThanTheQueues()
        {
            var rig = new Rig();
            var krtu = await rig.Launch();
            var services = typeof(KrtuworksClient).GetField("s", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(krtu)!;
            var listed = ((IEnumerable<PlayerData>)services.GetType().GetMethod("PlayerOwners", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(services, null)!)
                .Select(owner => owner.GetType()).ToList();
            var all = typeof(PlayerData).Assembly.GetTypes().Where(t => typeof(PlayerData).IsAssignableFrom(t) && !t.IsAbstract).ToList();
            Assert.That(all.Except(listed), Is.Empty, "a class that keeps data for a player and is not in the list is never told the player is gone");
            Assert.That(listed.Count, Is.GreaterThan(8));
            await krtu.ShutdownAsync();
        }
    }
}
