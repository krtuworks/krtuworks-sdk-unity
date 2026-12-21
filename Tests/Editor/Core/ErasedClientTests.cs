#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Krtuworks.Internal;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>The fence of an erasure across clients on one store (the permanent mark an erasure leaves) and the sweep of what a client that died left.</summary>
    public class ErasedClientTests
    {
        const string Client = "buried.test.native";
        const string P = "krtu:buried.test.native:";
        const string A = "pw_guest_aaaaaaaaaaaa";
        const string B = "pw_guest_bbbbbbbbbbbb";

        /// <summary>A store that holds the writes of keys that contain <c>:events:</c> until released, and counts the reads of keys under <c>watched</c>.</summary>
        sealed class Watched : IKrtuStore
        {
            internal readonly MemoryStore Inner = new MemoryStore();
            readonly TaskCompletionSource<bool> open = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly TaskCompletionSource<bool> Reached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            internal int MarkReads;
            internal bool Hold = true;

            internal void Release() => open.TrySetResult(true);

            public Task<string?> GetAsync(string key)
            {
                if (key.StartsWith(OwnerKeys.ErasedPrefix(Client), StringComparison.Ordinal)) MarkReads++;
                return Inner.GetAsync(key);
            }

            public async Task SetAsync(string key, string value)
            {
                if (Hold && key.Contains(":events:"))
                {
                    Reached.TrySetResult(true);
                    await open.Task;
                }
                await Inner.SetAsync(key, value);
            }

            public Task DeleteAsync(string key) => Inner.DeleteAsync(key);

            public Task<IReadOnlyList<string>> KeysAsync(string prefix) => Inner.KeysAsync(prefix);
        }

        [Test]
        public async Task AWriteAnotherClientHeldWhileTheFirstErasedItsOwnerDoesNotSurvive_ControlAnotherOwnerStaysAndAWriteThatNamesNoOwnerReadsNoMark()
        {
            var shared = new Watched();
            var first = new ErasedOwners(Client);
            var second = new ErasedOwners(Client);
            var learned = new List<string>();
            second.OnLearned(learned.Add);
            var firstStore = first.Guard(shared.Inner);
            var secondStore = second.Guard(shared);

            var held = secondStore.SetAsync($"{P}events:{A}", "{\"events\":[1]}");
            await shared.Reached.Task;
            await first.FenceAsync(A);
            shared.Release();
            await held;
            Assert.That(await shared.Inner.GetAsync($"{P}events:{A}"), Is.Null, "the erased owner's held write is gone");
            Assert.That(second.Has(A), Is.True, "and the second client counts the account as deleted from now on");
            Assert.That(learned, Is.EqualTo(new[] { A }), "and is told once");
            await secondStore.SetAsync($"{P}events:{A}", "{\"events\":[2]}");
            Assert.That(await shared.Inner.GetAsync($"{P}events:{A}"), Is.Null, "a later write for the owner is dropped without landing");

            await secondStore.SetAsync($"{P}progress:{B}", "{\"ops\":1}");
            Assert.That(await shared.Inner.GetAsync($"{P}progress:{B}"), Is.EqualTo("{\"ops\":1}"), "control: another owner's write stays");
            var before = shared.MarkReads;
            await secondStore.SetAsync($"{P}statKinds", "{}");
            await secondStore.SetAsync($"{P}config:WEB", "{}");
            Assert.That(shared.MarkReads, Is.EqualTo(before), "a write that names no owner reads no mark");
            await firstStore.SetAsync($"{P}progress:{A}", "{}");
            Assert.That(await shared.Inner.GetAsync($"{P}progress:{A}"), Is.Null, "the first client drops its own");
        }

        [Test]
        public async Task ARecordThatCarriesItsOwnerIsHeldBackTheSameWay_TheMarkNamesNoIdOfTheAccount_ControlAnotherOwnersRecordStays()
        {
            var store = new MemoryStore();
            var first = new ErasedOwners(Client);
            var second = new ErasedOwners(Client);
            first.Guard(store);
            var secondStore = second.Guard(store);
            await first.FenceAsync(A);
            await secondStore.SetAsync($"{P}upload:u1", $"{{\"owner\":\"{A}\",\"slot\":\"s\"}}");
            await secondStore.SetAsync($"{P}upload:u2", $"{{\"owner\":\"{B}\",\"slot\":\"s\"}}");
            Assert.That(await store.GetAsync($"{P}upload:u1"), Is.Null);
            Assert.That(await store.GetAsync($"{P}upload:u2"), Is.Not.Null);
            foreach (var key in await store.KeysAsync("")) Assert.That(key, Does.Not.Contain(A), "no key of the store names the deleted account");
        }

        [Test]
        public async Task ALaunchDeletesWhatADeadClientLeftForAnErasedOwner_AnonymousDataAndOtherOwnersStay()
        {
            var store = new MemoryStore();
            var first = new ErasedOwners(Client);
            first.Guard(store);
            await first.FenceAsync(A);
            foreach (var key in new[] { $"events:{A}", $"events:{A}:p:chunk", $"bugs:{A}:r1" }) await store.SetAsync(P + key, "1");
            await store.SetAsync($"{P}upload:u1", $"{{\"owner\":\"{A}\"}}");
            foreach (var key in new[] { $"events:{B}", "events:anon" }) await store.SetAsync(P + key, "1");
            await store.SetAsync($"{P}upload:u2", $"{{\"owner\":\"{B}\"}}");
            var later = new ErasedOwners(Client);
            later.Guard(store);
            await later.SweepAsync();
            var left = (await store.KeysAsync(P)).Where(k => !k.StartsWith(OwnerKeys.ErasedPrefix(Client), StringComparison.Ordinal)).OrderBy(k => k, StringComparer.Ordinal).ToArray();
            Assert.That(left, Is.EqualTo(new[] { $"{P}events:{B}", $"{P}events:anon", $"{P}upload:u2" }.OrderBy(k => k, StringComparer.Ordinal).ToArray()));
        }
    }
}
