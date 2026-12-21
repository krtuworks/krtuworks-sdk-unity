#nullable enable
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Internal
{
    /// <summary>
    /// The saves kept on this device until the server has them: where each one is stored, when it was last sent, and the lane (one per
    /// player, slot and device) it goes in, oldest first. Holds no state of its own; <see cref="Files"/> decides what to do with them.
    /// </summary>
    internal sealed class UploadLanes
    {
        readonly string clientId;
        readonly IKrtuStore store;

        internal UploadLanes(string clientId, IKrtuStore store)
        {
            this.clientId = clientId;
            this.store = store;
        }

        internal string Key(string uploadId) => $"krtu:{clientId}:upload:{uploadId}";
        internal string Prefix => $"krtu:{clientId}:upload:";
        internal string SentPrefix => $"krtu:{clientId}:uploadSent:";
        internal string SentKey(string uploadId) => $"{SentPrefix}{uploadId}";

        internal string OrderPrefix => OwnerKeys.ClientPrefix(clientId) + OwnerKeys.UploadOrderFamily;

        static string LaneId(string owner, string slot, string? device) => new JArray(owner, slot, device == null ? JValue.CreateNull() : new JValue(device)).ToString(Formatting.None);

        /// <summary>One lane per player, slot and device: its saves go one at a time, oldest first.</summary>
        internal string Lock(PendingUpload upload) => $"krtu:{clientId}:uploadLane:{LaneId(upload.Owner, upload.Slot, upload.Device)}";

        readonly Dictionary<string, long> given = new Dictionary<string, long>();

        /// <summary>
        /// The next number of a lane's saves: above the last one given on this device, which is kept in the store apart from the saves themselves
        /// (they leave it when sent, the number does not), and above the last one given in this run even if the store could not be read.
        /// </summary>
        internal async Task<long> NextOrderAsync(PendingUpload upload)
        {
            var key = $"{OrderPrefix}{LaneId(upload.Owner, upload.Slot, upload.Device)}";
            using (await Locks.Take($"krtu:{clientId}:uploadOrdering", store))
            {
                var text = await store.GetAsync(key);
                long stored = text != null && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
                long next;
                lock (given)
                {
                    given.TryGetValue(key, out var mine);
                    next = System.Math.Max(stored, mine) + 1;
                    given[key] = next;
                }
                await store.SetAsync(key, next.ToString(CultureInfo.InvariantCulture));
                return next;
            }
        }

        /// <summary>The account of `owner` is gone: its lanes' counters go with its saves.</summary>
        internal async Task ForgetOrdersAsync(string owner)
        {
            await Erasing.EachAsync(store.KeysAsync(OrderPrefix), async key =>
            {
                if (OwnerKeys.OwnerOfKey(clientId, key) == owner) await store.DeleteAsync(key);
            });
        }

        internal async Task ForgetAsync(string uploadId)
        {
            await store.DeleteAsync(Key(uploadId));
            await store.DeleteAsync(SentKey(uploadId));
        }

        /// <summary>When the upload was last sent; null when it never was.</summary>
        internal async Task<long?> SentAtAsync(PendingUpload upload)
        {
            var text = await store.GetAsync(SentKey(upload.UploadId));
            if (text != null && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var at)) return at;
            return upload.V == 2 ? (long?)null : upload.SavedAt;
        }

        /// <summary>
        /// Saves count in the order of their persistent number, never by the device clock (a clock set wrong, or corrected when the network
        /// returns, must not let an older save replace a newer one). A save made before saves were numbered (no number) is older than every
        /// numbered one and is ordered among its kind by its clock time.
        /// </summary>
        internal static int Compare(PendingUpload a, PendingUpload b)
        {
            if (a.Order.HasValue && b.Order.HasValue) return a.Order != b.Order ? (a.Order < b.Order ? -1 : 1) : string.CompareOrdinal(a.UploadId, b.UploadId);
            if (a.Order.HasValue || b.Order.HasValue) return a.Order.HasValue ? 1 : -1;
            if (a.SavedAt != b.SavedAt) return a.SavedAt < b.SavedAt ? -1 : 1;
            if (a.Seq != b.Seq) return a.Seq < b.Seq ? -1 : 1;
            return string.CompareOrdinal(a.UploadId, b.UploadId);
        }

        /// <summary>The store's uploads of `upload`'s lane, oldest first.</summary>
        internal async Task<List<PendingUpload>> LaneAsync(PendingUpload upload)
        {
            var output = new List<PendingUpload>();
            foreach (var key in await store.KeysAsync(Prefix))
            {
                var u = await Json.Get<PendingUpload>(store, key);
                if (u != null && u.Owner == upload.Owner && u.Slot == upload.Slot && u.Device == upload.Device) output.Add(u);
            }
            output.Sort(Compare);
            return output;
        }
    }
}
