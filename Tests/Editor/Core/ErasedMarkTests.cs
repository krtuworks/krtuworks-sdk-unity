#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>
    /// An erasure is not finished until the permanent mark for the other clients is in the store; the save counter of a player is found by its key like every other
    /// family of <see cref="OwnerKeys"/>.
    /// </summary>
    public class ErasedMarkTests
    {
        const string A = "pw_guest_aaaaaaaaaaaa";
        const string B = "pw_guest_bbbbbbbbbbbb";
        const string Client = "krtu:buried.test.native";
        const string Note = Client + ":erasing";
        const string Terms = "TERMS:v1 PRIVACY:v2";
        static readonly byte[] Bytes = System.Text.Encoding.UTF8.GetBytes("save");

        static string Lane(string owner) => $"{Client}:{OwnerKeys.UploadOrderFamily}{new JArray(owner, "s", JValue.CreateNull()).ToString(Formatting.None)}";

        /// <summary>A store that refuses the calls the matcher names, <c>Times</c> times in all, once <c>Armed</c>.</summary>
        sealed class Refusing : ISecretStore, IProcessScoped
        {
            public ProcessScope ProcessScope => ProcessScope.Single;
            internal readonly MemoryStore Inner = new MemoryStore();
            internal Func<string, string, bool> Match = (_, _) => false;
            internal int Times;
            internal bool Armed;
            /// <summary>Runs once, before the first write of the permanent mark that follows a refused one: a second client finishes a write in that gap.</summary>
            internal Func<Task>? Gap;

            void Check(string op, string key)
            {
                if (Armed && Times > 0 && Match(op, key))
                {
                    Times--;
                    throw new InvalidOperationException("the store refused");
                }
            }

            public Task<string?> GetAsync(string key) { Check("get", key); return Inner.GetAsync(key); }
            public async Task SetAsync(string key, string value)
            {
                Check("set", key);
                if (Gap != null && Armed && Times == 0 && key.StartsWith($"{Client}:erased:"))
                {
                    var gap = Gap;
                    Gap = null;
                    await gap();
                }
                await Inner.SetAsync(key, value);
            }
            public Task DeleteAsync(string key) { Check("delete", key); return Inner.DeleteAsync(key); }
            public Task<IReadOnlyList<string>> KeysAsync(string prefix) => Inner.KeysAsync(prefix);
        }

        static Reply Deleted() => new Reply { Status = 401, Json = new JObject { ["error"] = new JObject { ["code"] = "account_deleted", ["message"] = "x" } } };

        static async Task Told(KrtuworksClient krtu, FakeServer server)
        {
            server.On("POST", "/v1/events", _ => Deleted());
            krtu.Track("screen_view", new { screen = "x" });
            await krtu.OnlineAsync();
            for (var i = 0; i < 400 && krtu.Player != null; i++) await Task.Delay(10);
            await krtu.ReadyAsync();
        }

        static async Task<List<string>> OfAsync(IKrtuStore store, string subject)
        {
            var found = new List<string>();
            foreach (var key in await store.KeysAsync(Client))
            {
                if (key.EndsWith(":tokens") || key.Contains(":launch:")) continue;
                var value = await store.GetAsync(key) ?? "";
                if (key.Contains(subject) || value.Contains($"\"owner\":\"{subject}\"") || value.Contains(subject)) found.Add(key);
            }
            return found;
        }

        static IEnumerable<TestCaseData> Steps()
        {
            yield return new TestCaseData("the mark, refused once (the second try of the same launch takes it)", new Func<string, string, bool>((op, key) => op == "set" && key.StartsWith($"{Client}:erased:")), 1, true).SetName("MarkRefusedOnce");
            yield return new TestCaseData("the mark, refused for the whole launch", new Func<string, string, bool>((op, key) => op == "set" && key.StartsWith($"{Client}:erased:")), 2, false).SetName("MarkRefusedForTheLaunch");
            yield return new TestCaseData("the note", new Func<string, string, bool>((op, key) => op == "set" && key == Note), 1, true).SetName("NoteRefusedOnce");
            yield return new TestCaseData("the announcements of the player", new Func<string, string, bool>((op, key) => op == "delete" && key == $"{Client}:announcements:{A}"), 1, false).SetName("AnnouncementsRefusedOnce");
            yield return new TestCaseData("the save counter of the player", new Func<string, string, bool>((op, key) => op == "delete" && key == Lane(A)), 1, false).SetName("SaveCounterRefusedOnce");
            yield return new TestCaseData("the stored identity of the player", new Func<string, string, bool>((op, key) => op == "delete" && key.EndsWith(":tokens")), 1, false).SetName("IdentityRefusedOnce");
        }

        [TestCaseSource(nameof(Steps))]
        public async Task AnErasureWhoseWriteFailsOnce_IsNotFinishedUntilTheMarkIsIn_ALateWriteOfASecondClientIsGoneAfterTheNextStart_OtherPlayersAndAnonymousDataStay(string name, Func<string, string, bool> match, int times, bool finishesAtOnce)
        {
            var server = new FakeServer();
            server.GuestRoutes(A);
            server.ConfigRoute(new JObject());
            server.Offline.Add("/v1/apps/buried/files/s");
            var store = new Refusing { Match = match, Times = times };
            var secrets = new Refusing { Match = match, Times = times };
            var first = await KrtuworksClient.InitializeAsync(server.Options(null, null, o => { o.Store = store; o.Secrets = secrets; }));
            await first.SignInAsGuestAsync("2000-01-01", Terms);
            await first.ReadyAsync();
            try { await first.SaveFileAsync("s", Bytes, null); } catch (KrtuworksException) { }
            await store.Inner.SetAsync($"{Client}:events:{B}", "{}");
            await store.Inner.SetAsync(Lane(B), "3");
            await store.Inner.SetAsync($"{Client}:events:anon", "{}");
            Assert.That(await store.Inner.GetAsync(Lane(A)), Is.Not.Null, $"{name}: the player has a save counter on the device");
            store.Armed = true;
            secrets.Armed = true;
            await Told(first, server);
            store.Armed = false;
            secrets.Armed = false;
            var marked = (await store.Inner.KeysAsync($"{Client}:erased:")).Count == 1;
            var noteKept = (await store.Inner.GetAsync(Note))?.Contains(A) == true;
            if (finishesAtOnce)
            {
                Assert.That(noteKept, Is.False, $"{name}: finished in this launch, no note");
                Assert.That(marked, Is.True);
            }
            else if (name.StartsWith("the mark"))
            {
                Assert.That(marked, Is.False, $"{name}: the mark was refused both times");
                Assert.That(noteKept, Is.True, "and the note stays, so the next start does it again");
            }
            // a second client's late write, after the erasure said what it said
            await store.Inner.SetAsync($"{Client}:events:{A}:late", $"{{\"owner\":\"{A}\"}}");
            await store.Inner.SetAsync(Lane(A), "9");
            await first.ShutdownAsync();
            // every object is closed; a new start
            var again = await KrtuworksClient.InitializeAsync(server.Options(null, null, o => { o.Store = store; o.Secrets = secrets; }));
            await again.ReadyAsync();
            await again.ShutdownAsync();
            Assert.That(await OfAsync(store.Inner, A), Is.Empty, $"{name}: nothing of the player is left after the new start");
            Assert.That(await store.Inner.GetAsync(Note), Is.Null, "the note is gone once the work is done");
            Assert.That((await store.Inner.KeysAsync($"{Client}:erased:")).Count, Is.EqualTo(1), "the permanent mark is in the store");
            Assert.That(await store.Inner.GetAsync($"{Client}:events:{B}"), Is.EqualTo("{}"), "another player stays");
            Assert.That(await store.Inner.GetAsync(Lane(B)), Is.EqualTo("3"), "and its save counter is not reset");
            Assert.That(await store.Inner.GetAsync($"{Client}:events:anon"), Is.EqualTo("{}"), "anonymous data stays");
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task AWriteAnotherClientCompletesBetweenTheTwoWritesOfThePermanentMark_IsErasedOnceTheMarkIsIn_ControlAnotherPlayersQueueSurvives(bool restart)
        {
            var server = new FakeServer();
            server.GuestRoutes(A);
            server.ConfigRoute(new JObject());
            var gapRan = false;
            var store = new Refusing { Match = (op, key) => op == "set" && key.StartsWith($"{Client}:erased:"), Times = 1 };
            store.Gap = async () =>
            {
                gapRan = true;
                await store.Inner.SetAsync($"{Client}:events:{A}", "{\"late\":1}");
                await store.Inner.SetAsync(Lane(A), "9");
            };
            var secrets = new Refusing();
            var first = await KrtuworksClient.InitializeAsync(server.Options(null, null, o => { o.Store = store; o.Secrets = secrets; }));
            await first.SignInAsGuestAsync("2000-01-01", Terms);
            await first.ReadyAsync();
            await store.Inner.SetAsync($"{Client}:events:{B}", "{}");
            await store.Inner.SetAsync(Lane(B), "3");
            store.Armed = true;
            await Told(first, server);
            store.Armed = false;
            Assert.That(gapRan, Is.True, "the second client wrote between the two attempts");
            Assert.That((await store.Inner.KeysAsync($"{Client}:erased:")).Count, Is.EqualTo(1), "the mark is in the store");
            Assert.That(await OfAsync(store.Inner, A), Is.Empty, "nothing of the erased player is left, before any restart");
            Assert.That(await store.Inner.GetAsync(Note), Is.Null, "the note is closed");
            Assert.That(await store.Inner.GetAsync($"{Client}:events:{B}"), Is.EqualTo("{}"), "control: the other player's queue survives");
            Assert.That(await store.Inner.GetAsync(Lane(B)), Is.EqualTo("3"), "control: its save counter survives");
            await first.ShutdownAsync();
            if (restart)
            {
                var again = await KrtuworksClient.InitializeAsync(server.Options(null, null, o => { o.Store = store; o.Secrets = secrets; }));
                await again.ReadyAsync();
                await again.ShutdownAsync();
                Assert.That(await OfAsync(store.Inner, A), Is.Empty);
                Assert.That(await store.Inner.GetAsync($"{Client}:events:{B}"), Is.EqualTo("{}"));
            }
        }

        [Test]
        public void TheSaveCounterOfAPlayerIsFoundByItsKeyInTheOneListOfOwnerFamilies_AnotherPlayerAndADamagedKeyAreNotTaken()
        {
            const string Id = "buried.test.native";
            Assert.That(OwnerKeys.OwnerOfKey(Id, Lane(A)), Is.EqualTo(A));
            Assert.That(OwnerKeys.OwnerOfWrite(Id, Lane(B), "4"), Is.EqualTo(B));
            Assert.That(OwnerKeys.OwnerOfKey(Id, $"{Client}:{OwnerKeys.UploadOrderFamily}not json"), Is.Null);
            Assert.That(OwnerKeys.OwnerOfKey(Id, Lane(PlayerData.Anonymous)), Is.Null, "the anonymous owner is never erased");
            Assert.That(OwnerKeys.JsonKeyPrefixes(Id), Is.EqualTo(new[] { $"{Client}:{OwnerKeys.UploadOrderFamily}" }));
        }

        [Test]
        public async Task AStartSweepsTheSaveCounterOfAnErasedPlayerAndLeavesTheCounterOfAnotherPlayer_ControlWithNoMarkNothingIsSwept()
        {
            var store = new MemoryStore();
            await store.SetAsync(Lane(A), "5");
            await store.SetAsync(Lane(B), "7");
            var quiet = new ErasedOwners("buried.test.native");
            quiet.Guard(store);
            await quiet.SweepAsync();
            Assert.That(await store.GetAsync(Lane(A)), Is.EqualTo("5"), "control: with no mark the counter stays");
            var marker = new ErasedOwners("buried.test.native");
            marker.Guard(store);
            Assert.That(await marker.FenceAsync(A), Is.True);
            var later = new ErasedOwners("buried.test.native");
            later.Guard(store);
            await later.SweepAsync();
            Assert.That(await store.GetAsync(Lane(A)), Is.Null);
            Assert.That(await store.GetAsync(Lane(B)), Is.EqualTo("7"));
        }
    }
}
