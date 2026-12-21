#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>The player's inventory: read from the server, kept on the device for offline showing, and told to the app's listener whenever a server answer replaced the copy.</summary>
    internal sealed class EconomyInventoryReads
    {
        readonly EconomyCalls calls;
        readonly EconomyCopy copy;
        readonly EconomyFillStore fills;
        readonly Action<string, JObject> resumeFill;
        readonly string? locale;

        /// <param name="resumeFill">Sends a fill that was left pending again in the background.</param>
        /// <param name="locale">The language names are read in (the season's name); null reads the English ones.</param>
        internal EconomyInventoryReads(EconomyCalls calls, EconomyCopy copy, EconomyFillStore fills, Action<string, JObject> resumeFill, string? locale)
        {
            this.locale = locale;
            this.calls = calls;
            this.copy = copy;
            this.fills = fills;
            this.resumeFill = resumeFill;
        }

        /// <summary>Called with the inventory each time a server answer replaced the copy kept on this device.</summary>
        internal event Action<EconomyInventory>? Changed;

        /// <summary>
        /// `GET /v1/me/economy`: the server's inventory, kept on this device for offline showing.
        /// An answer whose request started before the copy's newest answer (a read or a fill) replaces nothing: the newer copy
        /// comes back instead. So does an answer to a read during which a fill succeeded: it may predate the fill, and the copy is
        /// marked to be read again.
        /// </summary>
        internal async Task<EconomyInventory> GetAsync()
        {
            var owner = calls.Player();
            await fills.DropExpiredAsync(owner);
            foreach (var fill in await fills.PendingAsync(owner)) resumeFill(owner, fill);
            var seq = await copy.BeginAsync(owner);
            Answer answer;
            try { answer = await calls.Call(owner, null, "/v1/me/economy", query: new Dictionary<string, string?> { ["locale"] = locale }); }
            catch (Exception)
            {
                await copy.FinishAsync(owner, seq);
                throw;
            }
            return await AnsweredAsync(owner, seq, answer.Json ?? new JObject());
        }

        /// <summary>
        /// Ends read <paramref name="seq"/> with its answer: whether a write finished during the read and what is done with the
        /// answer are decided in one section of the owner's lock, so a fill that finishes in between can never mark this read too late.
        /// </summary>
        async Task<EconomyInventory> AnsweredAsync(string owner, long seq, JObject raw)
        {
            EconomyInventory? aside = null;
            (JObject? Raw, bool Taken) outcome = (null, false);
            using (await copy.LockAsync(owner))
            {
                var (_, wrote) = await copy.LeaveAsync(owner, seq, false);
                if (wrote || (await fills.PendingAsync(owner)).Count > 0) aside = await SetAsideLockedAsync(owner, raw);
                else outcome = await copy.KeepLockedAsync(owner, seq, _ => raw, false, raw);
            }
            return aside ?? (await ToldAsync(owner, outcome, false)).Inventory ?? EconomyParse.InventoryOf(raw, false, await fills.PendingSlotsAsync(owner));
        }

        /// <summary>
        /// A read answered while a write finished (or that the list of requests in flight cannot vouch for), or while a fill's outcome
        /// is unknown, may carry the view from before the write: it replaces nothing and clears no pending resync, which stays until a
        /// read that started after the last write, and after every unknown fill has ended, has answered. Without a copy the answer is shown but not kept.
        /// </summary>
        async Task<EconomyInventory> SetAsideLockedAsync(string owner, JObject raw)
        {
            var kept = await copy.KeptAsync(owner);
            var pending = await fills.PendingSlotsAsync(owner);
            if (kept == null) return EconomyParse.InventoryOf(raw, true, pending);
            await copy.SetResyncAsync(owner);
            return EconomyParse.InventoryOf(await copy.ShownAsync(owner, kept), true, pending);
        }

        /// <summary>
        /// Writes what <paramref name="build"/> makes of the kept copy, under the copy's lock, when the answer of request
        /// <paramref name="seq"/> is newer than the one the copy holds; gives the inventory the copy holds afterwards.
        /// </summary>
        internal async Task<(EconomyInventory? Inventory, bool Taken)> KeepIfNewerAsync(string owner, long seq, Func<JObject?, JObject?> build, bool carryResync = false, bool unsure = false, string? ended = null)
        {
            (JObject? Raw, bool Taken) outcome;
            using (await copy.LockAsync(owner)) outcome = await copy.KeepLockedAsync(owner, seq, build, carryResync, null);
            return await ToldAsync(owner, outcome, unsure, ended);
        }

        async Task<(EconomyInventory? Inventory, bool Taken)> ToldAsync(string owner, (JObject? Raw, bool Taken) outcome, bool unsure, string? ended = null)
        {
            // `ended`: the fill whose result this answer is, still stored for a moment, is not pending any more.
            var pending = await fills.PendingSlotsAsync(owner, ended);
            var inventory = outcome.Raw == null ? null : EconomyParse.InventoryOf(outcome.Raw, false, pending);
            // An answer whose balance may be the older one is told as stale until the read that follows it has answered.
            var told = outcome.Raw == null ? null : EconomyParse.InventoryOf(outcome.Raw, unsure, pending);
            // The answer is the owner's: another player who signed in meanwhile hears nothing of it.
            if (outcome.Taken && told != null && calls.Subject == owner) Raise(told);
            return (inventory, outcome.Taken);
        }

        /// <summary>The copy of the inventory kept on this device (<see cref="EconomyInventory.Stale"/>), or null when there is none for this player.</summary>
        internal async Task<EconomyInventory?> GetKeptAsync()
        {
            var owner = calls.Subject;
            if (owner == null) return null;
            var kept = await copy.KeptAsync(owner);
            return kept != null && calls.Subject == owner ? EconomyParse.InventoryOf(await copy.ShownAsync(owner, kept), true, await fills.PendingSlotsAsync(owner)) : null;
        }

        /// <summary>Tells the listeners the kept copy again, with the slots whose fill is pending as they are now.</summary>
        internal async Task AnnounceAsync(string owner)
        {
            var kept = await copy.KeptAsync(owner);
            if (kept == null || calls.Subject != owner) return;
            Raise(EconomyParse.InventoryOf(await copy.ShownAsync(owner, kept), await copy.NeedsResyncAsync(owner), await fills.PendingSlotsAsync(owner)));
        }

        /// <summary>One independent read whose failure is left for the next read to show.</summary>
        internal async Task RefreshQuietlyAsync()
        {
            try { await GetAsync(); }
            catch (Exception) { /* the next read shows it */ }
        }

        internal void Raise(EconomyInventory inventory)
        {
            Listeners.Tell(Changed, inventory);
        }
    }
}
