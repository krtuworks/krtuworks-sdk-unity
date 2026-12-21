#nullable enable
using Krtuworks.Internal;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>At a Steam player's arrival: every purchase the device started and did not finish is found and the server asked to settle it.</summary>
    internal sealed class EconomyRecovery
    {
        /// <summary>The waits between the launch's searches for a purchase whose first answer never came.</summary>
        internal static readonly int[] SearchWaitsMs = { 5000, 15000, 45000, 120000 };
        /// <summary>A record is dropped only by an empty search this long after the first empty one.</summary>
        internal const long EmptyForMs = 120000;

        readonly Resolved options;
        readonly EconomyCalls calls;
        readonly EconomyRecords records;
        readonly EconomyPurchases purchases;
        readonly CancellationToken stop;

        internal EconomyRecovery(Resolved options, EconomyCalls calls, EconomyRecords records, EconomyPurchases purchases, CancellationToken stop)
        {
            this.options = options;
            this.calls = calls;
            this.records = records;
            this.purchases = purchases;
            this.stop = stop;
        }

        /// <summary>
        /// Every purchase this device started and did not finish is found and the server asked to settle it (Steam approved: it
        /// completes; still waiting: it stays). A record without the purchase's id is searched by its request id; an empty answer is
        /// no proof the request never arrived, so it is asked again after 5, 15, 45 and 120 seconds and the record is dropped only
        /// by an empty answer at least 120 seconds after the first empty one. Then every unfinished purchase the server lists is
        /// settled the same way. Nothing is cancelled here.
        /// </summary>
        internal async Task RecoverAsync(string owner, int turn)
        {
            var settled = new HashSet<string>();
            try
            {
                foreach (var entry in (await records.AllAsync(owner)).Properties().ToList())
                    if (entry.Value is JObject record) await RecoverRecordAsync(owner, turn, entry.Name, record, settled);
                foreach (var purchase in await purchases.ListAsync(owner, turn, 20, null))
                    if (PurchaseStatuses.InProgress(purchase.Status) && settled.Add(purchase.Id)) await purchases.SyncAsync(owner, turn, purchase.Id);
            }
            catch (KrtuworksException) { /* the next launch tries again */ }
            catch (OperationCanceledException) { /* shut down */ }
        }

        async Task RecoverRecordAsync(string owner, int turn, string requestId, JObject record, HashSet<string> settled)
        {
            var purchaseId = (string?)record["purchaseId"];
            for (var round = 0; purchaseId == null; round++)
            {
                if (round > 0)
                {
                    if (round > SearchWaitsMs.Length) return;
                    await options.Delay(TimeSpan.FromMilliseconds(SearchWaitsMs[round - 1]), stop);
                }
                calls.StillOwner(owner, turn);
                var found = await purchases.ListAsync(owner, turn, null, requestId);
                if (found.Count > 0)
                {
                    purchaseId = found[0].Id;
                    await records.UpdateAsync(owner, requestId, r => r["purchaseId"] = purchaseId);
                    break;
                }
                var now = options.WallClockMs();
                var firstEmpty = (long?)record["firstEmptyAt"];
                if (firstEmpty != null && now >= firstEmpty && now - firstEmpty >= EmptyForMs)
                {
                    await records.WriteAsync(owner, requestId, null);
                    return;
                }
                if (firstEmpty == null || now < firstEmpty)
                {
                    // The first empty answer, or the clock was set back: the wait starts again from now.
                    record["firstEmptyAt"] = now;
                    await records.UpdateAsync(owner, requestId, r => r["firstEmptyAt"] = now);
                }
            }
            settled.Add(purchaseId);
            var purchase = await purchases.SyncAsync(owner, turn, purchaseId);
            if (!PurchaseStatuses.InProgress(purchase.Status)) await records.WriteAsync(owner, requestId, null);
        }
    }
}
