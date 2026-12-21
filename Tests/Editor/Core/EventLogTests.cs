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
    /// <summary>The waiting events are stored one record per write: a write costs what it adds, and nothing is lost to a crash or a second queue.</summary>
    public class EventLogTests
    {
        const string ClientId = "buried.test.native";
        const string Owner = "pw_guest_aaaaaaaaaaaa";
        static string Key => $"krtu:{ClientId}:events:{Owner}";

        /// <summary>A store that counts the bytes written under the events keys and can fail chosen calls.</summary>
        sealed class WatchedStore : IKrtuStore
        {
            internal readonly MemoryStore Inner = new MemoryStore();
            internal long Written;
            internal Func<string, bool>? FailSet;
            internal Func<string, bool>? FailDelete;

            public Task<string?> GetAsync(string key) => Inner.GetAsync(key);

            public Task SetAsync(string key, string value)
            {
                if (FailSet != null && FailSet(key)) throw new InvalidOperationException("quota");
                if (key.Contains(":events:")) Written += value.Length;
                return Inner.SetAsync(key, value);
            }

            public Task DeleteAsync(string key)
            {
                if (FailDelete != null && FailDelete(key)) throw new InvalidOperationException("app closed");
                return Inner.DeleteAsync(key);
            }

            public Task<IReadOnlyList<string>> KeysAsync(string prefix) => Inner.KeysAsync(prefix);
        }

        sealed class Rig
        {
            internal WatchedStore Store = new WatchedStore();
            internal Func<EventQueue> Make = null!;
        }

        static async Task<Rig> Build(FakeServer server)
        {
            server.GuestRoutes();
            var rig = new Rig();
            var secrets = new MemoryStore();
            var opts = Resolved.From(server.Options(secrets, secrets));
            var clock = new Clock();
            var identity = new Identity(opts, rig.Store, secrets, server, clock, null);
            await identity.SignInAsGuestAsync("2000-01-01", "TERMS:v1 PRIVACY:v2", false);
            var api = new Api(opts, identity, server, clock);
            string? Subject() => identity.Player?.Subject;
            rig.Make = () => new EventQueue(opts, rig.Store, clock, api, Subject);
            return rig;
        }

        static WireEvent Made(string id) => new WireEvent { Id = id, Type = "button", CreatedAt = Clock.IsoNow(), LaunchId = "l", MonotonicMs = 1, Data = new JObject { ["name"] = id } };

        static async Task Legacy(IKrtuStore store, IEnumerable<WireEvent> pending, FrozenBatch? batch = null) =>
            await Json.Put(store, Key, new EventQueueState { Pending = pending.ToList(), Batch = batch });

        /// <summary>The ids of every event waiting under `key`, in order: the events kept in the queue's own record, then the stored records.</summary>
        internal static async Task<List<string>> StoredIds(IKrtuStore store, string key)
        {
            var ids = new List<string>();
            var head = await Json.Get<EventQueueState>(store, key);
            if (head != null) ids.AddRange(head.Pending.Select(e => e.Id));
            foreach (var k in (await store.KeysAsync(key + ":p:")).OrderBy(k => k, StringComparer.Ordinal))
                ids.AddRange((Json.Read<List<WireEvent>>(await store.GetAsync(k)) ?? new List<WireEvent>()).Select(e => e.Id));
            return ids;
        }

        static Task<List<string>> Stored(IKrtuStore store) => StoredIds(store, Key);

        static void Accept(FakeServer server, List<string> names, List<string>? batches = null)
        {
            server.On("POST", "/v1/events", call =>
            {
                var events = ((JArray)call.Json!["events"]!).Cast<JObject>().ToList();
                lock (names) names.AddRange(events.Select(e => (string?)e["data"]?["name"] ?? ""));
                batches?.Add((string)call.Json["batchId"]!);
                return FakeServer.Ok(new JObject
                {
                    ["batchId"] = call.Json["batchId"], ["accepted"] = new JArray(events.Select(e => e["id"])),
                    ["duplicate"] = new JArray(), ["rejected"] = new JArray(), ["retry"] = new JArray(), ["telemetry"] = true,
                });
            });
        }

        [Test]
        public async Task AWriteWhileOfflineCostsWhatItAddsNotTheWholeWaitingQueue_ControlNothingIsLostAndAllIsSentInOrder()
        {
            var server = new FakeServer();
            var rig = await Build(server);
            await Legacy(rig.Store.Inner, Enumerable.Range(0, 3000).Select(i => Made($"old-{i:D5}")));
            var events = rig.Make();
            events.Add("button", new JObject { ["name"] = "first" }, null, null, null);
            await events.PersistAsync();
            var after = rig.Store.Written;
            for (var i = 0; i < 20; i++)
            {
                events.Add("button", new JObject { ["name"] = $"new-{i}" }, null, null, null);
                await events.PersistAsync();
            }
            Assert.That(rig.Store.Written - after, Is.LessThan(120_000), "20 one-event writes");
            Assert.That(await events.SizeAsync(Owner), Is.EqualTo(3021));
            var names = new List<string>();
            Accept(server, names);
            await events.FlushAsync(true, 50);
            Assert.That(names.Count, Is.EqualTo(3021));
            Assert.That(names.Take(3000), Is.EqualTo(Enumerable.Range(0, 3000).Select(i => $"old-{i:D5}")));
            Assert.That(await Stored(rig.Store.Inner), Is.Empty);
            Assert.That(await rig.Store.Inner.KeysAsync($"krtu:{ClientId}:events:"), Is.Empty, "an empty queue leaves nothing behind");
        }

        [Test]
        public async Task HundredsOfSmallWritesLeaveFewStoredRecords_AndEveryEventIsStillThereInOrder()
        {
            var server = new FakeServer();
            var rig = await Build(server);
            var events = rig.Make();
            for (var i = 0; i < 300; i++)
            {
                events.Add("button", new JObject { ["name"] = $"e-{i:D3}" }, null, null, null);
                await events.PersistAsync();
            }
            Assert.That((await rig.Store.KeysAsync(Key + ":p:")).Count, Is.LessThanOrEqualTo(24));
            Assert.That((await Stored(rig.Store.Inner)).Count, Is.EqualTo(300));
            var names = new List<string>();
            Accept(server, names);
            await events.FlushAsync(true, 50);
            Assert.That(names.Count, Is.EqualTo(300));
            Assert.That(names, Is.EqualTo(names.OrderBy(n => n, StringComparer.Ordinal).ToList()), "sent in the order they were made");
        }

        [Test]
        public async Task AQueueAnOlderSdkLeftOnTheDeviceIsRead_ItsFrozenBatchGoesAgainUnchangedThenItsEventsThenTheNewOnes()
        {
            var server = new FakeServer();
            var rig = await Build(server);
            var pending = Enumerable.Range(0, 2600).Select(i => Made($"p-{i:D5}")).ToList();
            await Legacy(rig.Store.Inner, pending, new FrozenBatch { BatchId = "0192f2a1-0000-7000-8000-0000000000aa", Platform = "WEB", Build = "1", Events = new List<WireEvent> { Made("b-1"), Made("b-2") } });
            var events = rig.Make();
            events.Add("button", new JObject { ["name"] = "new" }, null, null, null);
            await events.PersistAsync();
            Assert.That(await events.SizeAsync(Owner), Is.EqualTo(2 + 2600 + 1));
            var names = new List<string>();
            var batches = new List<string>();
            Accept(server, names, batches);
            await events.FlushAsync(true, 50);
            Assert.That(batches[0], Is.EqualTo("0192f2a1-0000-7000-8000-0000000000aa"));
            Assert.That(names.Take(2), Is.EqualTo(new[] { "b-1", "b-2" }));
            Assert.That(names.Count, Is.EqualTo(2603));
            Assert.That(names.Skip(2).Take(2600), Is.EqualTo(pending.Select(e => e.Id)), "the older events in their order");
            Assert.That(names.Distinct().Count(), Is.EqualTo(names.Count), "each once");
        }

        [Test]
        public async Task AWriteTheStoreRefusesPartWayLosesNothing_ControlAWorkingStore()
        {
            var server = new FakeServer();
            var rig = await Build(server);
            var events = rig.Make();
            events.Add("button", new JObject { ["name"] = "a" }, null, null, null);
            await events.PersistAsync();
            rig.Store.FailSet = k => k.Contains(":p:");
            events.Add("button", new JObject { ["name"] = "b" }, null, null, null);
            await AsyncAssert.ThrowsAsync<InvalidOperationException>(() => events.PersistAsync());
            Assert.That(await events.SizeAsync(Owner), Is.EqualTo(2), "the first is stored, the second waits in memory");
            rig.Store.FailSet = null;
            await events.PersistAsync();
            Assert.That((await Stored(rig.Store.Inner)).Count, Is.EqualTo(2));
        }

        [Test]
        public async Task AFlushCutShortAfterTheBatchWasKeptSendsEveryEventAtLeastOnce_ControlTheBatchGoesAgainUnchanged()
        {
            var server = new FakeServer();
            var rig = await Build(server);
            var events = rig.Make();
            for (var i = 0; i < 5; i++) events.Add("button", new JObject { ["name"] = $"e-{i}" }, null, null, null);
            await events.PersistAsync();
            var names = new List<string>();
            Accept(server, names);
            rig.Store.FailDelete = k => k.Contains(":p:");
            await AsyncAssert.ThrowsAsync<InvalidOperationException>(() => events.FlushAsync(true));
            rig.Store.FailDelete = null;
            await events.FlushAsync(true, 10);
            Assert.That(names.Distinct().OrderBy(n => n, StringComparer.Ordinal), Is.EqualTo(new[] { "e-0", "e-1", "e-2", "e-3", "e-4" }));
        }

        [Test]
        public async Task TwoQueuesWritingAtOnceKeepEveryEventOfBoth_AndOneFlushSendsThemAll()
        {
            var server = new FakeServer();
            var rig = await Build(server);
            var a = rig.Make();
            var b = rig.Make();
            for (var round = 0; round < 12; round++)
            {
                a.Add("button", new JObject { ["name"] = $"a-{round}" }, null, null, null);
                b.Add("button", new JObject { ["name"] = $"b-{round}" }, null, null, null);
                await Task.WhenAll(a.PersistAsync(), b.PersistAsync());
            }
            Assert.That(await a.SizeAsync(Owner), Is.EqualTo(24));
            Assert.That(await b.SizeAsync(Owner), Is.EqualTo(24));
            var names = new List<string>();
            Accept(server, names);
            await a.FlushAsync(true, 10);
            Assert.That(names.Distinct().Count(), Is.EqualTo(24));
            Assert.That(await b.SizeAsync(Owner), Is.EqualTo(0));
        }

        [Test]
        public async Task AQueueOverItsLimitDropsTheOldestAndCountsThem_ControlUnderTheLimitNothingIsDropped()
        {
            var server = new FakeServer();
            var rig = await Build(server);
            await Legacy(rig.Store.Inner, Enumerable.Range(0, 49_000).Select(i => new WireEvent { Id = $"s-{i:D6}", Type = "button", CreatedAt = Clock.IsoNow(), LaunchId = "l" }));
            var events = rig.Make();
            await events.PersistAsync();
            Assert.That(await events.SizeAsync(Owner), Is.EqualTo(49_000), "under the limit nothing is dropped");
            for (var i = 0; i < 3; i++)
            {
                for (var j = 0; j < 400; j++) events.Add("button", new JObject { ["name"] = $"n-{i}-{j}" }, null, null, null);
                await events.PersistAsync();
            }
            var size = await events.SizeAsync(Owner);
            Assert.That(size, Is.InRange(47_001, 50_000));
            var state = await Json.Get<EventQueueState>(rig.Store.Inner, Key);
            Assert.That(state!.Dropped, Is.EqualTo(49_000 + 1200 - size));
        }
    }
}
