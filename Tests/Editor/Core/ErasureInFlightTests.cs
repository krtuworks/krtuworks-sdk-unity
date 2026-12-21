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
    /// <summary>
    /// What is being written for an account when its erasure runs is not left behind: the erasure waits for the write under way and drops what is written
    /// after it, so once it said done the device holds nothing of the player, also after a restart. The save of the next player is not touched.
    /// </summary>
    public class ErasureInFlightTests
    {
        const string A = "pw_guest_aaaaaaaaaaaa";
        const string B = "pw_guest_bbbbbbbbbbbb";
        const string Client = "krtu:buried.test.native";
        const string Note = Client + ":erasing";
        const string Terms = "TERMS:v1 PRIVACY:v2";

        /// <summary>A store that holds the first write whose key <see cref="HoldWrite"/> names until the test lets it go.</summary>
        sealed class GatedStore : IKrtuStore
        {
            internal readonly MemoryStore Inner = new MemoryStore();
            internal Func<string, bool>? HoldWrite;
            internal readonly TaskCompletionSource<bool> Reached = new TaskCompletionSource<bool>();
            internal readonly TaskCompletionSource<bool> Open = new TaskCompletionSource<bool>();

            public Task<string?> GetAsync(string key) => Inner.GetAsync(key);
            public Task DeleteAsync(string key) => Inner.DeleteAsync(key);
            public Task<IReadOnlyList<string>> KeysAsync(string prefix) => Inner.KeysAsync(prefix);

            public async Task SetAsync(string key, string value)
            {
                var hold = HoldWrite;
                if (hold != null && hold(key))
                {
                    HoldWrite = null;
                    Reached.TrySetResult(true);
                    await Open.Task;
                }
                await Inner.SetAsync(key, value);
            }
        }

        static Reply Deleted() => new Reply { Status = 401, Json = new JObject { ["error"] = new JObject { ["code"] = "account_deleted", ["message"] = "x" } } };

        static async Task<KrtuworksClient> Guest(FakeServer server, IKrtuStore store, MemoryStore secrets)
        {
            var krtu = await KrtuworksClient.InitializeAsync(server.Options(secrets, secrets, o => o.Store = store));
            await krtu.SignInAsGuestAsync("2000-01-01", Terms);
            await krtu.ReadyAsync();
            return krtu;
        }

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
            foreach (var key in await store.KeysAsync(""))
            {
                var value = await store.GetAsync(key) ?? "";
                if (key.Contains(subject) || value.Contains($"\"owner\":\"{subject}\"")) found.Add(key);
            }
            return found.Where(k => !k.EndsWith(":tokens")).ToList();
        }

        static readonly byte[] Bytes = System.Text.Encoding.UTF8.GetBytes("save");

        [TestCase("write")]
        [TestCase("seq")]
        public async Task ASaveHeldAtItsWriteOrItsNumberWhenTheAccountIsErasedLeavesNothingOfThePlayer(string point)
        {
            var server = new FakeServer();
            server.GuestRoutes(A);
            server.ConfigRoute(new JObject());
            server.OnPrefix("PUT", "/v1/apps/buried/files", _ => new Reply { Status = 201, Json = new JObject { ["file"] = new JObject { ["id"] = "fv_1", ["slot"] = "s" } } });
            var store = new GatedStore();
            var secrets = new MemoryStore();
            var krtu = await Guest(server, store, secrets);
            store.HoldWrite = key => point == "write" ? key.StartsWith($"{Client}:upload:") : key.StartsWith($"{Client}:uploadOrder:");
            var saving = Task.Run(async () =>
            {
                try { await krtu.SaveFileAsync("s", Bytes, null); return "saved"; }
                catch (KrtuworksException e) { return e.Code; }
            });
            await store.Reached.Task;
            var erasing = Told(krtu, server);
            await Task.Delay(60);
            store.Open.TrySetResult(true);
            await erasing;
            Assert.That(await saving, Is.EqualTo("account_deleted"));
            await krtu.ShutdownAsync();
            Assert.That(await OfAsync(store, A), Is.Empty, "no key of the player is left");
            Assert.That(await store.GetAsync(Note), Is.Null);
            var again = await KrtuworksClient.InitializeAsync(server.Options(secrets, secrets, o => o.Store = store));
            await again.ReadyAsync();
            Assert.That(await OfAsync(store, A), Is.Empty, "and none comes back after a restart");
            await again.ShutdownAsync();
        }

        [Test]
        public async Task ControlASaveHeldAtItsWriteOfAPlayerWhoIsNotErasedLandsAndIsSent()
        {
            var server = new FakeServer();
            server.GuestRoutes(A);
            server.ConfigRoute(new JObject());
            server.OnPrefix("PUT", "/v1/apps/buried/files", _ => new Reply { Status = 201, Json = new JObject { ["file"] = new JObject { ["id"] = "fv_1", ["slot"] = "s" } } });
            var store = new GatedStore();
            var krtu = await Guest(server, store, new MemoryStore());
            store.HoldWrite = key => key.StartsWith($"{Client}:upload:");
            var saving = krtu.SaveFileAsync("s", Bytes, null);
            await store.Reached.Task;
            store.Open.TrySetResult(true);
            Assert.That((await saving).Id, Is.EqualTo("fv_1"));
            Assert.That(server.Calls.Count(c => c.Method == "PUT"), Is.EqualTo(1));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ASaveOnItsWayToTheServerWhenTheAccountIsErasedLeavesNoMarkOfThePlayerBehind()
        {
            var server = new FakeServer();
            server.GuestRoutes(A);
            server.ConfigRoute(new JObject());
            var reached = new TaskCompletionSource<bool>();
            var open = new TaskCompletionSource<bool>();
            server.OnAsync("PUT", "/v1/apps/buried/files/s", async _ =>
            {
                reached.TrySetResult(true);
                await open.Task;
                return new Reply { Status = 201, Json = new JObject { ["file"] = new JObject { ["id"] = "fv_1", ["slot"] = "s" } } };
            });
            var store = new GatedStore();
            var krtu = await Guest(server, store, new MemoryStore());
            var saving = Task.Run(async () =>
            {
                try { await krtu.SaveFileAsync("s", Bytes, null); } catch (KrtuworksException) { }
            });
            await reached.Task;
            await Told(krtu, server);
            open.TrySetResult(true);
            await saving;
            await Task.Delay(40);
            Assert.That(await OfAsync(store, A), Is.Empty);
            Assert.That(await store.KeysAsync($"{Client}:upload"), Is.Empty, "not even the mark that the save was sent");
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task TheNextPlayerOfTheSameDeviceKeepsASaveOfTheSameName()
        {
            var server = new FakeServer();
            server.GuestRoutes(A);
            server.ConfigRoute(new JObject());
            var store = new GatedStore();
            var secrets = new MemoryStore();
            var krtu = await Guest(server, store, secrets);
            await Told(krtu, server);
            await krtu.ShutdownAsync();
            await secrets.DeleteAsync($"{Client}:deviceKey");
            var next = new FakeServer();
            next.GuestRoutes(B);
            next.ConfigRoute(new JObject());
            next.Offline.Add("/v1/apps/buried/files/s");
            var second = await Guest(next, store, secrets);
            try { await second.SaveFileAsync("s", Bytes, null); } catch (KrtuworksException) { }
            Assert.That((await OfAsync(store, B)).Count(k => k.Contains(":upload:")), Is.EqualTo(1), "the new player's save of the slot is queued");
            Assert.That(await OfAsync(store, A), Is.Empty);
            await second.ShutdownAsync();
        }
    }
}
