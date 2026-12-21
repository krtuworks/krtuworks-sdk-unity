#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>What a deleted account left on the device is erased also when the store refuses a key or the app closes in the middle: a durable note, every part on its own, the next launch finishes.</summary>
    public class ErasureTests
    {
        const string A = "pw_guest_aaaaaaaaaaaa";
        const string B = "pw_guest_bbbbbbbbbbbb";
        const string ClientId = "buried.test.native";
        const string Client = "krtu:buried.test.native";
        const string Note = Client + ":erasing";

        /// <summary>A store that refuses: once for one matching call, or for every call (the app was closed in the middle of a step).</summary>
        sealed class FaultyStore : ISecretStore
        {
            internal readonly MemoryStore Inner = new MemoryStore();
            internal Func<string, string, bool>? FailOnce;
            /// <summary>Refuses every matching call for as long as it is set.</summary>
            internal Func<string, string, bool>? Deny;
            internal bool Dead;
            int? budget;

            internal void DieAfter(int calls) => budget = calls;
            internal void Revive() { Dead = false; budget = null; FailOnce = null; }

            void Check(string op, string key)
            {
                if (budget != null)
                {
                    if (budget <= 0) Dead = true;
                    else budget--;
                }
                if (Dead) throw new InvalidOperationException("the store is gone");
                if (Deny != null && Deny(op, key)) throw new InvalidOperationException("the store refuses");
                if (FailOnce != null && FailOnce(op, key))
                {
                    FailOnce = null;
                    throw new InvalidOperationException("the store refused once");
                }
            }

            public Task<string?> GetAsync(string key) { Check("get", key); return Inner.GetAsync(key); }
            public Task SetAsync(string key, string value) { Check("set", key); return Inner.SetAsync(key, value); }
            public Task DeleteAsync(string key) { Check("delete", key); return Inner.DeleteAsync(key); }
            public Task<IReadOnlyList<string>> KeysAsync(string prefix) { Check("keys", prefix); return Inner.KeysAsync(prefix); }
        }

        /// <summary>A part that keeps `count` keys per owner and clears them one by one, like a part with a prefix to clear.</summary>
        sealed class Part : PlayerData
        {
            readonly IKrtuStore store;
            readonly string name;
            readonly int count;
            internal Part(IKrtuStore store, string name, int count) { this.store = store; this.name = name; this.count = count; }

            internal override Task DeleteAsync(string owner) =>
                Erasing.EachAsync(Enumerable.Range(0, count).Select(i => $"{name}:{owner}:{i}"), store.DeleteAsync);
        }

        static async Task Seed(IKrtuStore store, IEnumerable<string> names, string owner, int count)
        {
            foreach (var name in names)
                for (var i = 0; i < count; i++) await store.SetAsync($"{name}:{owner}:{i}", "{}");
        }

        static async Task<List<string>> Left(FaultyStore store, string owner) =>
            (await store.Inner.KeysAsync("")).Where(k => k.Contains($":{owner}:")).OrderBy(k => k, StringComparer.Ordinal).ToList();

        static OwnerErasure Erasure(FaultyStore store, string[] parts, int count, Func<string?>? playing = null) =>
            new OwnerErasure(store, ClientId, ProcessScope.Single, _ => Task.FromResult(true), parts.Select(p => (PlayerData)new Part(store, p, count)).ToList(), playing ?? (() => null), _ => Task.FromResult(true));

        [Test]
        public async Task AStoreThatRefusesOneKeyOnceDoesNotStopTheOtherPartsOrTheOtherKeys_TheNextLaunchFinishesTheRest()
        {
            var store = new FaultyStore();
            var parts = new[] { "events", "economy", "files" };
            await Seed(store.Inner, parts, "owner1", 3);
            await Seed(store.Inner, parts, "owner2", 3);
            store.FailOnce = (op, key) => op == "delete" && key == "economy:owner1:1";
            await Erasure(store, parts, 3).EraseAsync("owner1");
            Assert.That(await Left(store, "owner1"), Is.EqualTo(new[] { "economy:owner1:1" }), "only the key the store refused is left: every other key of every part is gone");
            Assert.That(await store.Inner.GetAsync(Note), Is.EqualTo("[\"owner1\"]"), "the note stays while a key is left");
            Assert.That((await Left(store, "owner2")).Count, Is.EqualTo(9), "control: another player's data is all there");

            await Erasure(store, parts, 3).FinishLeftAsync();
            Assert.That(await Left(store, "owner1"), Is.Empty);
            Assert.That(await store.Inner.GetAsync(Note), Is.Null, "the note goes when every part is done");
            Assert.That((await Left(store, "owner2")).Count, Is.EqualTo(9), "another player's data is still all there");
        }

        [Test]
        public async Task TheAppClosedBetweenTwoParts_TheNoteWasWrittenFirstAndTheRestIsErasedOnTheNextLaunch()
        {
            var store = new FaultyStore();
            var parts = new[] { "events", "economy", "files" };
            await Seed(store.Inner, parts, "owner1", 2);
            await Seed(store.Inner, parts, "owner2", 2);
            // The note (a read and a write) and the first part (two deletes) work, then the process is gone.
            store.DieAfter(4);
            await Erasure(store, parts, 2).EraseAsync("owner1");
            store.Revive();
            Assert.That(await store.Inner.GetAsync(Note), Is.EqualTo("[\"owner1\"]"), "the note survived the stop");
            var remaining = await Left(store, "owner1");
            Assert.That(remaining.Count, Is.InRange(1, 5), "part of the data is gone, part is not: " + string.Join(", ", remaining));
            await Erasure(store, parts, 2).FinishLeftAsync();
            Assert.That(await Left(store, "owner1"), Is.Empty);
            Assert.That(await store.Inner.GetAsync(Note), Is.Null);
            Assert.That((await Left(store, "owner2")).Count, Is.EqualTo(6), "control: another player's data stays");
        }

        [Test]
        public async Task ANoteThatNamesThePlayerWhoPlaysNowKeepsItsDataAndStaysOnTheNoteUntilTheDataIsErased()
        {
            var store = new FaultyStore();
            await Seed(store.Inner, new[] { "events" }, "owner1", 2);
            await store.Inner.SetAsync(Note, "[\"owner1\"]");
            await Erasure(store, new[] { "events" }, 2, () => "owner1").FinishLeftAsync();
            Assert.That((await Left(store, "owner1")).Count, Is.EqualTo(2), "the data of a player who plays is not touched");
            Assert.That(await store.Inner.GetAsync(Note), Is.EqualTo("[\"owner1\"]"), "the note goes only when the data is gone");
        }

        [Test]
        public async Task AFirstPartFailingDoesNotStopTheLoopOfKeysOfAnother_ControlEveryKeyOfAPartIsTried()
        {
            var store = new FaultyStore();
            var keys = Enumerable.Range(0, 5).Select(i => $"k:{i}").ToList();
            foreach (var key in keys) await store.Inner.SetAsync(key, "{}");
            store.FailOnce = (op, key) => op == "delete" && key == "k:1";
            await AsyncAssert.ThrowsAsync<InvalidOperationException>(() => Erasing.EachAsync(keys, store.DeleteAsync));
            Assert.That(await store.Inner.KeysAsync("k:"), Is.EqualTo(new[] { "k:1" }), "every other key was tried and is gone");
        }

        [Test]
        public async Task ADeletedAccountWhoseEconomyKeyTheStoreRefusesOnceIsErasedAtTheNextLaunch_ANewGuestOfTheSameDeviceKeepsItsData()
        {
            var store = new FaultyStore();
            var server = new FakeServer();
            server.GuestRoutes(A);
            server.ConfigRoute(new JObject());
            server.On("POST", "/v1/events", _ => FakeServer.Ok(new JObject { ["batchId"] = "b", ["accepted"] = new JArray(), ["duplicate"] = new JArray(), ["rejected"] = new JArray(), ["retry"] = new JArray(), ["telemetry"] = true }));
            KrtuworksOptions Launch(FakeServer s) => s.Options(store.Inner, null, o => o.Store = store);
            var krtu = await KrtuworksClient.InitializeAsync(Launch(server));
            await krtu.SignInAsGuestAsync("2000-01-01", "TERMS:v1 PRIVACY:v2");
            await krtu.ReadyAsync();
            foreach (var key in new[] { "economy:{p}", "economy:{p}:flights", "economy:{p}:pending", "events:{p}", "presence:{p}", "levels:{p}" })
                await store.Inner.SetAsync($"{Client}:{key.Replace("{p}", A)}", "{}");
            Assert.That((await store.Inner.KeysAsync($"{Client}:economy:{A}")).Count, Is.EqualTo(3), "control: the economy part holds several keys before the account goes");

            store.FailOnce = (op, key) => op == "delete" && key == $"{Client}:economy:{A}";
            server.On("POST", "/v1/events", _ => new Reply { Status = 401, Json = new JObject { ["error"] = new JObject { ["code"] = "account_deleted", ["message"] = "x" } } });
            krtu.Track("screen_view", new { screen = "b" });
            await krtu.OnlineAsync();
            for (var i = 0; i < 400 && krtu.Player != null; i++) await Task.Delay(10);
            Assert.That(krtu.Player, Is.Null);
            await krtu.ReadyAsync();
            Assert.That(await store.Inner.KeysAsync($"{Client}:economy:{A}"), Is.EqualTo(new[] { $"{Client}:economy:{A}" }), "only the refused key is left of the economy part");
            Assert.That(await store.Inner.GetAsync(Note), Is.EqualTo($"[\"{A}\"]"), "and the note says so");
            await krtu.ShutdownAsync();

            // The next launch: the same person signs in again and is a new subject (the stand-in server knows no key of the earlier guest, so the device makes a new one).
            await store.Inner.DeleteAsync($"{Client}:deviceKey");
            var again = new FakeServer();
            again.GuestRoutes(B);
            again.ConfigRoute(new JObject());
            again.On("POST", "/v1/events", _ => FakeServer.Ok(new JObject { ["batchId"] = "b", ["accepted"] = new JArray(), ["duplicate"] = new JArray(), ["rejected"] = new JArray(), ["retry"] = new JArray(), ["telemetry"] = true }));
            var second = await KrtuworksClient.InitializeAsync(Launch(again));
            await second.ReadyAsync();
            Assert.That(await store.Inner.KeysAsync($"{Client}:economy:{A}"), Is.Empty, "the launch finished the erasure");
            Assert.That(await store.Inner.GetAsync(Note), Is.Null, "and the note went");
            await second.SignInAsGuestAsync("2000-01-01", "TERMS:v1 PRIVACY:v2");
            await store.Inner.SetAsync($"{Client}:economy:{B}:flights", "{\"keep\":true}");
            await second.ShutdownAsync();
            var third = await KrtuworksClient.InitializeAsync(Launch(again));
            await third.ReadyAsync();
            Assert.That(await store.Inner.GetAsync($"{Client}:economy:{B}:flights"), Is.EqualTo("{\"keep\":true}"), "the new subject of the same person is not erased");
            await third.ShutdownAsync();
        }

        static Reply Deleted() => new Reply { Status = 401, Json = new JObject { ["error"] = new JObject { ["code"] = "account_deleted", ["message"] = "x" } } };

        static JObject EventsOk() => new JObject { ["batchId"] = "b", ["accepted"] = new JArray(), ["duplicate"] = new JArray(), ["rejected"] = new JArray(), ["retry"] = new JArray(), ["telemetry"] = true };

        static async Task Told(KrtuworksClient krtu)
        {
            krtu.Track("screen_view", new { screen = "b" });
            await krtu.OnlineAsync();
            for (var i = 0; i < 400 && krtu.Player != null; i++) await Task.Delay(10);
            await krtu.ReadyAsync();
        }

        [Test]
        public async Task ADeletedAccountWhoseNoteTheStoreRefusesKeepsItsIdentityOnTheDevice_TheNextLaunchIsToldAgainAndErases_ControlAStoreThatTakesTheNoteDropsTheIdentityAtOnce()
        {
            foreach (var noteRefused in new[] { true, false })
            {
                var store = new FaultyStore();
                var server = new FakeServer();
                server.GuestRoutes(A);
                server.ConfigRoute(new JObject());
                server.On("POST", "/v1/events", _ => FakeServer.Ok(EventsOk()));
                KrtuworksOptions Launch() => server.Options(store.Inner, null, o => o.Store = store);
                var krtu = await KrtuworksClient.InitializeAsync(Launch());
                await krtu.SignInAsGuestAsync("2000-01-01", "TERMS:v1 PRIVACY:v2");
                await krtu.ReadyAsync();
                var changes = new List<IdentityChange>();
                krtu.IdentityChanged += changes.Add;
                var flights = $"{Client}:economy:{A}:flights";
                await store.Inner.SetAsync(flights, "{}");
                store.Deny = (op, key) => (noteRefused && op == "set" && key == Note) || (op == "delete" && key == flights);
                server.On("POST", "/v1/events", _ => Deleted());
                await Told(krtu);
                Assert.That(krtu.Player, Is.Null, "the session ended either way");
                Assert.That(changes.Count(c => c.Type == "signed_out"), Is.EqualTo(1), "the game is told once");
                var note = await store.Inner.GetAsync(Note);
                var tokens = await store.Inner.GetAsync($"{Client}:tokens");
                Assert.That(note != null || tokens != null, "the note or the identity is on the device");
                if (noteRefused) Assert.That(note == null && tokens != null, "the identity stays, so that the next launch is told again");
                else Assert.That(note, Is.EqualTo($"[\"{A}\"]").And.Not.Null, "control: with the note written the identity goes") ;
                if (!noteRefused) Assert.That(tokens, Is.Null);
                Assert.That(await store.Inner.GetAsync(flights), Is.Not.Null, "the key the store refused is still there");
                await krtu.ShutdownAsync();

                // The next launch (the process ended before the erasure was done): the store works.
                store.Deny = null;
                var again = await KrtuworksClient.InitializeAsync(Launch());
                await again.ReadyAsync();
                if (noteRefused)
                {
                    // The mark the first launch left tells this one at its first write for the account; a launch that is not told by it learns from the server's refusal.
                    if (again.Player != null)
                    {
                        Assert.That(again.Player.Subject, Is.EqualTo(A), "the launch loads the stored identity");
                        await Told(again);
                    }
                }
                await again.ReadyAsync();
                Assert.That(again.Player, Is.Null);
                Assert.That(await store.Inner.GetAsync(flights), Is.Null, "the erasure is finished");
                Assert.That(await store.Inner.GetAsync(Note), Is.Null);
                Assert.That(await store.Inner.GetAsync($"{Client}:tokens"), Is.Null);
                await again.ShutdownAsync();
            }
        }

        [Test]
        public async Task ANoteTheStoreRefusesOnceIsWrittenAgainInTheSameLaunchWhilePartsAreLeft_ControlARefusalThatGoesOnLeavesNoNote()
        {
            foreach (var recovers in new[] { true, false })
            {
                var store = new FaultyStore();
                await Seed(store.Inner, new[] { "events" }, "owner1", 2);
                var refused = 0;
                store.Deny = (op, key) =>
                {
                    if (op == "delete" && key == "events:owner1:1") return true;
                    if (op == "set" && key == Note && (!recovers || refused < 1)) { refused++; return true; }
                    return false;
                };
                await Erasure(store, new[] { "events" }, 2).EraseAsync("owner1");
                if (recovers) Assert.That(await store.Inner.GetAsync(Note), Is.EqualTo("[\"owner1\"]"), "the note was written once the store took it");
                else Assert.That(await store.Inner.GetAsync(Note), Is.Null, "control: a store that never takes the note keeps none");
            }
        }

        [Test]
        public async Task AnErasureAskedAgainAfterAFailedOneDoesTheWorkAgain_AStoreThatAnswersAtOnce()
        {
            var store = new FaultyStore();
            await Seed(store.Inner, new[] { "events" }, "owner1", 2);
            store.FailOnce = (op, key) => op == "delete" && key == "events:owner1:1";
            var erasure = Erasure(store, new[] { "events" }, 2);
            await erasure.EraseAsync("owner1");
            Assert.That(await Left(store, "owner1"), Is.EqualTo(new[] { "events:owner1:1" }));
            await erasure.EraseAsync("owner1");
            Assert.That(await Left(store, "owner1"), Is.Empty, "the second ask erased what the first left, not the first one's finished work");
            Assert.That(await store.Inner.GetAsync(Note), Is.Null);
        }

        [Test]
        public async Task AnotherAccountSigningInRightAfterADeletedOneWhoseNoteTheStoreRefusesNeverDestroysTheOnlyTraceOfTheDeletedOne_ControlAStoreThatTakesTheNote()
        {
            foreach (var noteRefused in new[] { true, false })
            {
                var store = new FaultyStore();
                var server = new FakeServer();
                server.GuestRoutes(A);
                server.ConfigRoute(new JObject());
                server.On("POST", "/v1/events", _ => FakeServer.Ok(EventsOk()));
                var tokens = $"{Client}:tokens";
                var flights = $"{Client}:economy:{A}:flights";
                var opts = Resolved.From(server.Options(store.Inner, null, o => { o.Store = store; o.Secrets = store; }));
                var identity = new Identity(opts, store, store, server, new Clock(), null);
                await identity.LoadAsync();
                await identity.SignInAsGuestAsync("2000-01-01", "TERMS:v1 PRIVACY:v2", false);
                await store.Inner.SetAsync(flights, "{}");
                store.Deny = (op, key) => (noteRefused && op == "set" && key == Note) || (op == "delete" && key == flights);
                await identity.MarkDeletedAsync(A);
                Assert.That(identity.Player, Is.Null);

                var nonce = "";
                server.On("POST", "/oidc/token", _ => FakeServer.Ok(FakeServer.TokenAnswer(B, new JObject { ["nonce"] = nonce })));
                var url = await identity.BeginSignInAsync("http://127.0.0.1:5555/callback", false);
                var q = new Uri(url).Query.TrimStart('?').Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
                nonce = q["nonce"];
                var signedIn = await identity.CompleteSignInAsync($"http://127.0.0.1:5555/callback?code=c&state={q["state"]}");
                Assert.That(signedIn.Subject, Is.EqualTo(B), "the new player plays either way");
                var held = await store.Inner.GetAsync(tokens);
                var noted = await store.Inner.GetAsync(Note);
                Assert.That(noted != null && noted.Contains(A) || held != null && held.Contains(A), "the note or the identity of the deleted account is on the device");
                if (!noteRefused) Assert.That(noted, Is.EqualTo($"[\"{A}\"]"));

                // The store recovers: the next read of the tokens writes the note and the new player's tokens.
                store.Deny = (op, key) => op == "delete" && key == flights;
                var ticket = await identity.BeginSignOutAsync();
                Assert.That(ticket.Subject, Is.EqualTo(B));
                Assert.That(await store.Inner.GetAsync(Note), Is.EqualTo($"[\"{A}\"]"), "the note is written once the store takes it");
                Assert.That((await store.Inner.GetAsync(tokens))!, Does.Contain(B), "and the new player is stored");
            }
        }

        [Test]
        public async Task ANoteWrittenWhileTheOldIdentityCannotBeRemoved_TheNextLaunchNeverPlaysThatSubjectAndTheNoteStaysUntilEveryPartIsErased_ControlAStoredPlayerNotOnTheNotePlays()
        {
            var store = new FaultyStore();
            var server = new FakeServer();
            server.GuestRoutes(A);
            server.ConfigRoute(new JObject());
            server.On("POST", "/v1/events", _ => FakeServer.Ok(EventsOk()));
            KrtuworksOptions Launch() => server.Options(store.Inner, null, o => { o.Store = store; o.Secrets = store; });
            var tokens = $"{Client}:tokens";
            var flights = $"{Client}:economy:{A}:flights";
            var krtu = await KrtuworksClient.InitializeAsync(Launch());
            await krtu.SignInAsGuestAsync("2000-01-01", "TERMS:v1 PRIVACY:v2");
            await krtu.ReadyAsync();
            await krtu.ShutdownAsync();
            var control = await KrtuworksClient.InitializeAsync(Launch());
            Assert.That(control.Player?.Subject, Is.EqualTo(A), "control: a stored player the note does not name plays");
            await store.Inner.SetAsync(flights, "{}");
            store.Deny = (op, key) => op == "delete" && (key == tokens || key == flights);
            server.On("POST", "/v1/events", _ => Deleted());
            await Told(control);
            Assert.That(await store.Inner.GetAsync(Note), Is.EqualTo($"[\"{A}\"]"));
            Assert.That(await store.Inner.GetAsync(tokens), Is.Not.Null, "the store refused to remove the identity");
            await control.ShutdownAsync();

            var second = await KrtuworksClient.InitializeAsync(Launch());
            await second.ReadyAsync();
            Assert.That(second.Player, Is.Null, "the subject on the note is not a player");
            Assert.That(await store.Inner.GetAsync(Note), Is.EqualTo($"[\"{A}\"]"), "a part is left: the note stays");
            Assert.That(await store.Inner.GetAsync(flights), Is.Not.Null);
            await second.ShutdownAsync();

            store.Deny = null;
            var third = await KrtuworksClient.InitializeAsync(Launch());
            await third.ReadyAsync();
            Assert.That(third.Player, Is.Null);
            Assert.That(await store.Inner.GetAsync(flights), Is.Null);
            Assert.That(await store.Inner.GetAsync(Note), Is.Null, "the note went with the last part");
            Assert.That(await store.Inner.GetAsync(tokens), Is.Null);
            await third.ShutdownAsync();
        }

        /// <summary>A deleted guest A whose stored tokens the store will not remove: the note is written, every owner part is erased, the identity is the one trace left.</summary>
        static async Task<(FaultyStore Store, FakeServer Server, Func<KrtuworksOptions> Launch)> DeletedWithStuckTokens()
        {
            var store = new FaultyStore();
            var server = new FakeServer();
            server.GuestRoutes(A);
            server.ConfigRoute(new JObject());
            server.On("POST", "/v1/events", _ => FakeServer.Ok(EventsOk()));
            KrtuworksOptions Launch() => server.Options(store.Inner, null, o => { o.Store = store; o.Secrets = store; });
            var krtu = await KrtuworksClient.InitializeAsync(Launch());
            await krtu.SignInAsGuestAsync("2000-01-01", "TERMS:v1 PRIVACY:v2");
            await krtu.ReadyAsync();
            await store.Inner.SetAsync($"{Client}:economy:{A}:flights", "{}");
            store.Deny = (op, key) => op == "delete" && key == $"{Client}:tokens";
            server.On("POST", "/v1/events", _ => Deleted());
            await Told(krtu);
            Assert.That(krtu.Player, Is.Null);
            await krtu.ShutdownAsync();
            Assert.That(await store.Inner.GetAsync($"{Client}:tokens"), Does.Contain(A), "the store kept the identity");
            Assert.That(await store.Inner.GetAsync($"{Client}:economy:{A}:flights"), Is.Null, "every owner part is erased");
            Assert.That(await store.Inner.GetAsync(Note), Is.EqualTo($"[\"{A}\"]"), "so the note stays: the identity is the last part");
            return (store, server, Launch);
        }

        [Test]
        public async Task OnlyTheRemovalOfTheStoredIdentityFails_TheNoteStaysNoLaunchPlaysTheDeletedSubjectAndTheNoteGoesWithTheIdentity()
        {
            var (store, _, launch) = await DeletedWithStuckTokens();
            var stuck = await KrtuworksClient.InitializeAsync(launch());
            await stuck.ReadyAsync();
            Assert.That(stuck.Player, Is.Null);
            Assert.That(await store.Inner.GetAsync(Note), Is.EqualTo($"[\"{A}\"]"));
            await stuck.ShutdownAsync();

            store.Deny = null;
            var healthy = await KrtuworksClient.InitializeAsync(launch());
            await healthy.ReadyAsync();
            Assert.That(healthy.Player, Is.Null, "never published as the player");
            Assert.That(await store.Inner.GetAsync($"{Client}:tokens"), Is.Null);
            Assert.That(await store.Inner.GetAsync(Note), Is.Null, "the note went with the identity");
            await healthy.ShutdownAsync();
        }

        [Test]
        public async Task TheNoteCannotBeReadAtALaunch_TheStoredIdentityIsNotThePlayerAndIsLeftAsItIs()
        {
            var (store, _, launch) = await DeletedWithStuckTokens();
            store.Deny = (op, key) => op == "get" && key == Note;
            var blind = await KrtuworksClient.InitializeAsync(launch());
            await blind.ReadyAsync();
            Assert.That(blind.Player, Is.Null);
            await blind.ShutdownAsync();
            store.Deny = null;
            Assert.That(await store.Inner.GetAsync($"{Client}:tokens"), Does.Contain(A), "nothing was removed on a guess");
            Assert.That(await store.Inner.GetAsync(Note), Is.EqualTo($"[\"{A}\"]"));

            var healthy = await KrtuworksClient.InitializeAsync(launch());
            await healthy.ReadyAsync();
            Assert.That(healthy.Player, Is.Null);
            Assert.That(await store.Inner.GetAsync($"{Client}:tokens"), Is.Null);
            Assert.That(await store.Inner.GetAsync(Note), Is.Null);
            await healthy.ShutdownAsync();
        }

        [Test]
        public async Task AnotherPlayerSignsInAtALaunchThatCannotRemoveTheDeletedIdentity_TheNewRecordIsKeptAndTheNoteGoesAtTheNextHealthyLaunch()
        {
            var (store, server, launch) = await DeletedWithStuckTokens();
            store.Deny = (op, key) => op == "delete" && key == $"{Client}:tokens";
            var opts = Resolved.From(launch());
            var identity = new Identity(opts, store, store, server, new Clock(), null);
            await identity.LoadAsync();
            Assert.That(identity.Player, Is.Null);
            var nonce = "";
            server.On("POST", "/oidc/token", _ => FakeServer.Ok(FakeServer.TokenAnswer(B, new JObject { ["nonce"] = nonce })));
            var url = await identity.BeginSignInAsync("http://127.0.0.1:5555/callback", false);
            var q = new Uri(url).Query.TrimStart('?').Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
            nonce = q["nonce"];
            var signedIn = await identity.CompleteSignInAsync($"http://127.0.0.1:5555/callback?code=c&state={q["state"]}");
            Assert.That(signedIn.Subject, Is.EqualTo(B));
            Assert.That(await store.Inner.GetAsync($"{Client}:tokens"), Does.Contain(B), "the new record replaced the old identity");

            store.Deny = null;
            var again = await KrtuworksClient.InitializeAsync(launch());
            await again.ReadyAsync();
            Assert.That(again.Player?.Subject, Is.EqualTo(B), "the new player plays, the deleted one never");
            Assert.That(await store.Inner.GetAsync(Note), Is.Null);
            Assert.That(await store.Inner.GetAsync($"{Client}:tokens"), Does.Contain(B));
            await again.ShutdownAsync();
        }
    }
}
