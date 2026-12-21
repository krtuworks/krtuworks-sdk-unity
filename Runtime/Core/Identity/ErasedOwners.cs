#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Krtuworks.Internal
{
    /// <summary>
    /// The fence of an erasure. A save, a queued event or a report is made for its owner some time before it reaches the store (hashing, numbering, a
    /// timer); when the owner's account is erased in between, the write would land after the erasure said it was done. The store the SDK works on is
    /// wrapped here: <see cref="FenceAsync"/> waits for the writes of that owner already under way and from then on every write that belongs to the owner
    /// is dropped, so what the erasure deletes is all there will ever be. An owner is erased for good (a deleted account never plays again), so the
    /// fence is kept as long as the process runs.
    /// Another client on the same store (another copy of the game) is told by a permanent mark in the store, written before the erasure deletes anything: a write
    /// for an owner (see <see cref="OwnerKeys"/>) looks for the mark once it has landed and takes itself away when it finds it (and the account counts as deleted for
    /// this client too), so a write that was held while the other client erased lands for nothing. A write that names no owner costs no read.
    /// <see cref="SweepAsync"/> finishes what a client that died left.
    /// </summary>
    internal sealed class ErasedOwners
    {
        sealed class Writing
        {
            internal string Key = "";
            internal string Value = "";
            internal Task Done = Task.CompletedTask;
        }

        readonly string clientId;
        readonly HashSet<string> erased = new HashSet<string>();
        readonly HashSet<Writing> writing = new HashSet<Writing>();
        readonly Dictionary<string, string> hashes = new Dictionary<string, string>();
        IKrtuStore? inner;
        Action<string> learned = _ => { };

        internal ErasedOwners(string clientId) => this.clientId = clientId;

        /// <summary><paramref name="told"/> is called once for an owner this client learns of from another client's mark: the account is deleted, the same as if the server had said so.</summary>
        internal void OnLearned(Action<string> told) => learned = told;

        string MarkHash(string owner)
        {
            lock (hashes)
            {
                if (!hashes.TryGetValue(owner, out var hash)) hashes[owner] = hash = Ids.Sha256Hex(System.Text.Encoding.UTF8.GetBytes(owner));
                return hash;
            }
        }

        /// <summary>Whether the write of <paramref name="value"/> under <paramref name="key"/> belongs to <paramref name="owner"/>: the key names the owner, or the record does.</summary>
        static bool BelongsTo(string owner, string key, string value) => key.Contains(owner) || value.Contains($"\"owner\":\"{owner}\"");

        internal bool Has(string owner)
        {
            lock (erased) return erased.Contains(owner);
        }

        /// <summary>
        /// From now on nothing is written for <paramref name="owner"/>; completes once what was being written has ended. The answer is whether the mark for the other clients is in the store
        /// (written and read back): without it another client's late write is not recognised, so the erasure is not finished and is asked again. This client's own fence holds either way.
        /// </summary>
        internal async Task<bool> FenceAsync(string owner)
        {
            var marked = false;
            if (inner != null)
            {
                try
                {
                    var mark = OwnerKeys.ErasedPrefix(clientId) + MarkHash(owner);
                    await inner.SetAsync(mark, "1");
                    marked = await inner.GetAsync(mark) != null;
                }
                catch (Exception) { /* the store refused: the answer stays false */ }
            }
            Task[] pending;
            lock (erased)
            {
                erased.Add(owner);
                pending = writing.Where(w => BelongsTo(owner, w.Key, w.Value)).Select(w => w.Done).ToArray();
            }
            foreach (var done in pending)
            {
                try { await done; }
                catch (Exception) { /* the writer heard of it */ }
            }
            return marked;
        }

        /// <summary>Deletes what a client left for an owner that another one erased (and that this one has not heard of), the lines of that owner in shared records included: run at the start.</summary>
        internal async Task SweepAsync()
        {
            var store = inner;
            if (store == null) return;
            var markPrefix = OwnerKeys.ErasedPrefix(clientId);
            var marks = new HashSet<string>((await store.KeysAsync(markPrefix)).Select(k => k.Substring(markPrefix.Length)));
            if (marks.Count == 0) return;
            foreach (var key in await store.KeysAsync(OwnerKeys.ClientPrefix(clientId)))
            {
                var owner = OwnerKeys.OwnerOfKey(clientId, key) ?? (OwnerKeys.OwnedByRecord(clientId, key) ? OwnerKeys.OwnerOfWrite(clientId, key, await store.GetAsync(key) ?? "") : null);
                if (owner != null && marks.Contains(MarkHash(owner))) await store.DeleteAsync(key);
            }
            foreach (var record in OwnerKeys.Shared) await record.RemoveAsync(store, clientId, owner => marks.Contains(MarkHash(owner)));
        }

        /// <summary>Whether another client's mark of <paramref name="owner"/> is in the store; a positive answer is kept (an owner is erased for good).</summary>
        async Task<bool> MarkedAsync(string owner)
        {
            try
            {
                if (await inner!.GetAsync(OwnerKeys.ErasedPrefix(clientId) + MarkHash(owner)) == null) return false;
            }
            catch (Exception)
            {
                return false;
            }
            bool news;
            lock (erased) news = erased.Add(owner);
            if (news) learned(owner);
            return true;
        }

        /// <summary><paramref name="store"/> with the fence in front of its writes.</summary>
        internal IKrtuStore Guard(IKrtuStore store)
        {
            inner = store;
            return new Guarded(this, store);
        }

        sealed class Guarded : IKrtuStore, IProcessScoped
        {
            readonly ErasedOwners fence;
            readonly IKrtuStore store;

            internal Guarded(ErasedOwners fence, IKrtuStore store)
            {
                this.fence = fence;
                this.store = store;
            }

            public ProcessScope ProcessScope => ProcessScope.Of(store);

            public Task<string?> GetAsync(string key) => store.GetAsync(key);
            public Task DeleteAsync(string key) => store.DeleteAsync(key);
            public Task<IReadOnlyList<string>> KeysAsync(string prefix) => store.KeysAsync(prefix);

            public async Task SetAsync(string key, string value)
            {
                var write = new Writing { Key = key, Value = value };
                var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                write.Done = started.Task;
                lock (fence.erased)
                {
                    if (fence.erased.Any(owner => BelongsTo(owner, key, value))) return;
                    fence.writing.Add(write);
                }
                try
                {
                    await store.SetAsync(key, value);
                    started.TrySetResult(true);
                }
                catch (Exception e)
                {
                    started.TrySetException(e);
                    throw;
                }
                finally
                {
                    lock (fence.erased) fence.writing.Remove(write);
                }
                var owner = OwnerKeys.OwnerOfWrite(fence.clientId, key, value);
                if (owner != null && await fence.MarkedAsync(owner)) await store.DeleteAsync(key);
            }
        }
    }
}
