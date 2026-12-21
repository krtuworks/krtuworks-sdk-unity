#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>Filling a slot with currency: one fill per slot at a time, sent until its terminal answer is known, and what its answer does to the kept copy.</summary>
    internal sealed class EconomySlots
    {
        /// <summary>The waits before each repeat of a fill whose answer was lost; one more send follows each (the fill stays pending after the last).</summary>
        internal static readonly int[] FillRetryWaitsMs = { 250, 500, 1000, 2000, 4000 };

        readonly Resolved options;
        readonly EconomyCalls calls;
        readonly EconomyCopy copy;
        readonly EconomyFillStore pending;
        readonly EconomyInventoryReads reads;
        readonly CancellationToken stop;
        /// <summary>The fills of this client that have not ended, by player and slot: a second fill of the slot joins or waits for it.</summary>
        readonly Dictionary<string, (string ItemKey, Task<SlotFillResult> Task)> fills = new Dictionary<string, (string, Task<SlotFillResult>)>();

        internal EconomySlots(Resolved options, EconomyCalls calls, EconomyCopy copy, EconomyFillStore pending, EconomyInventoryReads reads, CancellationToken stop)
        {
            this.options = options;
            this.calls = calls;
            this.copy = copy;
            this.pending = pending;
            this.reads = reads;
            this.stop = stop;
        }

        /// <summary>
        /// Buys a slot item with currency into the empty slot <paramref name="index"/> of the slot group <paramref name="group"/>; see
        /// <see cref="Economy.FillSlotAsync"/>.
        /// </summary>
        internal async Task<SlotFillResult> FillAsync(int index, string itemKey, string group)
        {
            var owner = calls.Player();
            return await JoinOrStartAsync($"{owner}:{EconomyParse.SlotKey(group, index)}", itemKey, () => FillOnceAsync(owner, group, index, itemKey));
        }

        /// <summary>
        /// The fill running for <paramref name="id"/> when it is for the same item (its answer is shared); one for another item is
        /// waited for first. Otherwise <paramref name="run"/> starts and is kept as the running fill until it ends.
        /// </summary>
        async Task<SlotFillResult> JoinOrStartAsync(string id, string itemKey, Func<Task<SlotFillResult>> run)
        {
            while (true)
            {
                Task<SlotFillResult>? same = null;
                Task<SlotFillResult>? other = null;
                TaskCompletionSource<SlotFillResult>? mine = null;
                lock (fills)
                {
                    if (fills.TryGetValue(id, out var running))
                    {
                        if (running.ItemKey == itemKey) same = running.Task;
                        else other = running.Task;
                    }
                    else
                    {
                        mine = new TaskCompletionSource<SlotFillResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                        fills[id] = (itemKey, mine.Task);
                    }
                }
                if (same != null) return await same;
                if (mine == null)
                {
                    try { await other!; }
                    catch (Exception) { /* the other item's fill ended; this one goes on its own */ }
                    continue;
                }
                SlotFillResult result;
                try { result = await run(); }
                catch (Exception err)
                {
                    lock (fills) fills.Remove(id);
                    mine.SetException(err);
                    throw;
                }
                lock (fills) fills.Remove(id);
                mine.SetResult(result);
                return result;
            }
        }

        /// <summary>Sends a fill that was left pending again in the background (its answer is for whoever joins it).</summary>
        internal void Resume(string owner, JObject fill)
        {
            var id = $"{owner}:{EconomyParse.SlotKey(EconomyParse.GroupOf(fill), (int)fill["index"]!)}";
            lock (fills) if (fills.ContainsKey(id)) return;
            _ = JoinOrStartQuietly(id, EconomyParse.Text(fill["itemKey"]), () => SendAsync(owner, fill, true));
        }

        async Task JoinOrStartQuietly(string id, string itemKey, Func<Task<SlotFillResult>> run)
        {
            try { await JoinOrStartAsync(id, itemKey, run); }
            catch (Exception) { /* the next read or fill sends it again */ }
        }

        async Task<SlotFillResult> FillOnceAsync(string owner, string group, int index, string itemKey)
        {
            var readTried = false;
            while (true)
            {
                await pending.DropExpiredAsync(owner);
                var step = await pending.ClaimAsync(owner, group, index, itemKey, readTried);
                if (step.Fill != null) return await SendAsync(owner, step.Fill, false);
                if (step.Pending != null)
                {
                    var earlier = await SendEarlierAsync(owner, step.Pending, itemKey);
                    if (earlier != null) return earlier;
                    continue;
                }
                // No copy, or one a fill answered late left unsure: read it first (a read that fails leaves the copy as it is: a stale
                // version is refused without a charge).
                try { await reads.GetAsync(); }
                catch (Exception) when (step.HadCopy) { /* the kept copy is used */ }
                readTried = true;
            }
        }

        /// <summary>
        /// The earlier fill of this slot has no known end yet: it is sent again as it was, never as a new request. Its result when it is
        /// for the same item; null when the caller goes on (it was for another item and has ended).
        /// </summary>
        async Task<SlotFillResult?> SendEarlierAsync(string owner, JObject earlierFill, string itemKey)
        {
            Exception? failure = null;
            try
            {
                var earlier = await SendAsync(owner, earlierFill, true);
                if (EconomyParse.Text(earlierFill["itemKey"]) == itemKey) return earlier;
            }
            catch (Exception err) { failure = err; }
            if (failure != null)
            {
                var ended = !(await pending.PendingAsync(owner)).Any(p => EconomyParse.Text(p["requestId"]) == EconomyParse.Text(earlierFill["requestId"]));
                if (EconomyParse.Text(earlierFill["itemKey"]) == itemKey || !ended) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            }
            return null;
        }

        /// <summary>
        /// Sends <paramref name="fill"/> until the server's terminal answer is known: a result, or a refusal (4xx). The fill is already in
        /// the shared store (per player and slot; <see cref="EconomyFillStore.ClaimAsync"/> wrote it) BEFORE its first send, so a process that dies before any answer leaves it for the next
        /// start, and removed on the terminal answer. A failure that may have reached the server sends the same request again after a
        /// wait (<see cref="FillRetryWaitsMs"/>, one more send each); the server answers the stored result when it processed an earlier
        /// send (nothing is charged twice) and performs the fill when none arrived. No read is taken as fresh until that answer is known.
        /// A player who signed out meanwhile ends it: the fill is dropped. A fill past the age limit is not sent, whatever the send
        /// count: the age is checked before every send. <paramref name="resumed"/>: the fill was found in the store.
        /// </summary>
        async Task<SlotFillResult> SendAsync(string owner, JObject fill, bool resumed)
        {
            // The answer of an earlier send may have been lost: the copy is read again once the end is known.
            var uncertain = resumed;
            var requestId = EconomyParse.Text(fill["requestId"]);
            Exception? last = null;
            for (var sent = 1; ; sent++)
            {
                if (calls.Subject != owner)
                {
                    await pending.DropAsync(owner, requestId, true);
                    throw new KrtuworksException("signed_out", "No player is signed in.");
                }
                if (!pending.Young(fill))
                {
                    // Too old to send (a long wait, a sleeping device, a clock set back): the server's truth is read instead.
                    await pending.DropExpiredAsync(owner);
                    await pending.DropAsync(owner, requestId, true);
                    // One independent read, never a new send: a game that only listens to Changed shows the server's state. A failed read keeps the copy marked stale.
                    await reads.RefreshQuietlyAsync();
                    throw new KrtuworksException("fill_expired", "The fill is too old to be sent again; the inventory is read for the current state.", inner: last);
                }
                try
                {
                    var result = await SendOnceAsync(owner, fill);
                    await pending.DropAsync(owner, requestId, false);
                    if (uncertain || await copy.NeedsResyncAsync(owner)) _ = reads.RefreshQuietlyAsync();
                    return result;
                }
                catch (Exception err) when (!EconomyCalls.MayHaveReachedServer(err))
                {
                    await pending.DropAsync(owner, requestId, true);
                    if (uncertain || err is KrtuworksException { Code: "slot_version_stale" }) await reads.RefreshQuietlyAsync();
                    throw;
                }
                catch (Exception err)
                {
                    last = err;
                    if (!uncertain)
                    {
                        uncertain = true;
                        await copy.MarkResyncAsync(owner);
                        await reads.AnnounceAsync(owner);
                    }
                    if (sent > FillRetryWaitsMs.Length) throw;
                }
                await options.Delay(TimeSpan.FromMilliseconds(FillRetryWaitsMs[sent - 1]), stop);
            }
        }

        /// <summary>One send of <paramref name="fill"/> and what its answer does to the kept copy.</summary>
        async Task<SlotFillResult> SendOnceAsync(string owner, JObject fill)
        {
            var seq = await copy.BeginAsync(owner);
            Answer answer;
            try
            {
                var group = EconomyParse.GroupOf(fill);
                var path = group == Economy.DefaultSlotGroup ? $"/v1/me/economy/slots/{(int)fill["index"]!}/fill" : $"/v1/me/economy/slot-groups/{Uri.EscapeDataString(group)}/slots/{(int)fill["index"]!}/fill";
                answer = await calls.Call(owner, null, path, "POST",
                    new JObject { ["itemKey"] = fill["itemKey"], ["emptyVersion"] = fill["emptyVersion"], ["requestId"] = fill["requestId"] });
            }
            catch (Exception err)
            {
                // A fill that may have reached the server counts as a write: reads in flight may predate it.
                await copy.FinishAsync(owner, seq, EconomyCalls.MayHaveReachedServer(err));
                throw;
            }
            var (overlapped, _) = await copy.FinishAsync(owner, seq, true);
            var raw = answer.Json ?? new JObject();
            var result = new SlotFillResult
            {
                Slot = EconomyParse.SlotOf(raw["slot"] as JObject ?? new JObject(), EconomyParse.TextOrNull(raw["group"]) ?? EconomyParse.GroupOf(fill)),
                Wallet = raw["wallet"] is JObject wallet ? EconomyParse.WalletOf(wallet) : null,
                InstanceId = EconomyParse.Text(raw["instanceId"]),
                Replayed = (bool?)raw["replayed"] == true,
            };
            var (_, taken) = await reads.KeepIfNewerAsync(owner, seq, current => current == null ? null : Patched(current, raw), true, overlapped, EconomyParse.Text(fill["requestId"]));
            if (!taken)
            {
                // An answer newer than this fill is in the copy already. The slot this fill filled is written into it (only while the
                // copy still shows that slot empty at the version the fill named); the balance cannot be told (the server's commit
                // order is not the answer order), so the copy is marked for a new read, tried now and again before the next fill.
                await KeepFilledSlotAsync(owner, raw, EconomyParse.GroupOf(fill), EconomyParse.Text(fill["emptyVersion"]));
            }
            else if (overlapped)
            {
                // Another request of this device was in flight with this one: the server may have committed them in the other order, so
                // this answer's balance can be the older one. The copy is marked and read again (the answer order cannot tell).
                await copy.MarkResyncAsync(owner);
            }
            return result;
        }

        async Task KeepFilledSlotAsync(string owner, JObject fill, string group, string emptyVersion)
        {
            EconomyInventory? told = null;
            using (await copy.LockAsync(owner))
            {
                var kept = await copy.KeptAsync(owner);
                if (kept == null) return;
                if (fill["slot"] is JObject filled)
                {
                    var same = EconomyParse.RawSlots(kept, group).FirstOrDefault(s => (int?)s["index"] == (int?)filled["index"] && EconomyParse.Text(s["state"]) == "EMPTY" && EconomyParse.Text(s["emptyVersion"]) == emptyVersion);
                    if (same != null)
                    {
                        EconomyParse.ReplaceSlot(kept, group, filled);
                        await copy.WriteKeptAsync(owner, kept);
                        told = EconomyParse.InventoryOf(await copy.ShownAsync(owner, kept), true, await pending.PendingSlotsAsync(owner));
                    }
                }
                await copy.SetResyncAsync(owner);
            }
            if (told != null && calls.Subject == owner) reads.Raise(told);
        }

        /// <summary>The kept inventory with a fill's answer written in (the slot, the wallet it charged), built from the copy as it is now.</summary>
        static JObject Patched(JObject current, JObject fill)
        {
            var kept = (JObject)current.DeepClone();
            if (fill["slot"] is JObject slot) EconomyParse.ReplaceSlot(kept, EconomyParse.TextOrNull(fill["group"]) ?? Economy.DefaultSlotGroup, slot);
            if (fill["wallet"] is JObject wallet)
            {
                var wallets = kept["wallets"] as JArray ?? new JArray();
                var same = wallets.OfType<JObject>().FirstOrDefault(w => EconomyParse.Text(w["currency"]) == EconomyParse.Text(wallet["currency"]));
                if (same != null) same.Replace(wallet.DeepClone());
                else wallets.Add(wallet.DeepClone());
                kept["wallets"] = wallets;
            }
            return kept;
        }
    }
}
