#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Krtuworks.Internal
{
    /// <summary>
    /// A stored record that holds the lines of several owners under one key (a ledger that waits to be sent), so no key names an owner and
    /// the family list of <see cref="OwnerKeys"/> cannot find its owner's data. The module that keeps the record declares how one owner's lines
    /// are taken out of it; the erasure and the sweep do it under the record's own lock, the one every writer of the record takes.
    /// </summary>
    internal sealed class SharedOwnerRecord
    {
        readonly string family;
        readonly Func<string, Func<string, bool>, string?> without;

        /// <param name="family">The key after the client prefix.</param>
        /// <param name="without">The record's text without the lines of the owners <c>gone</c> says yes to; null when no line is left.</param>
        internal SharedOwnerRecord(string family, Func<string, Func<string, bool>, string?> without)
        {
            this.family = family;
            this.without = without;
        }

        internal string KeyOf(string clientId) => OwnerKeys.ClientPrefix(clientId) + family;

        /// <summary>The section every change of the record is made in (in this process and in every process that shares the store).</summary>
        internal string LockOf(string clientId) => KeyOf(clientId) + ":lock";

        /// <summary>Takes the lines of the owners <paramref name="gone"/> says yes to out of the record, when it has any; the record goes when nothing is left.</summary>
        internal async Task RemoveAsync(IKrtuStore store, string clientId, Func<string, bool> gone)
        {
            var key = KeyOf(clientId);
            using (await Locks.Take(LockOf(clientId), store))
            {
                var raw = await store.GetAsync(key);
                if (raw == null) return;
                var kept = without(raw, gone);
                if (kept == raw) return;
                if (kept == null) await store.DeleteAsync(key);
                else await store.SetAsync(key, kept);
            }
        }
    }

    /// <summary>What the device keeps for a deleted account inside records that several owners share: its lines go (one line of <see cref="OwnerKeys.Shared"/> per record).</summary>
    internal sealed class SharedOwnerRecords : PlayerData
    {
        readonly IKrtuStore store;
        readonly string clientId;

        internal SharedOwnerRecords(IKrtuStore store, string clientId)
        {
            this.store = store;
            this.clientId = clientId;
        }

        internal override Task DeleteAsync(string owner) => Erasing.EachAsync(OwnerKeys.Shared, record => record.RemoveAsync(store, clientId, who => who == owner));
    }
}
