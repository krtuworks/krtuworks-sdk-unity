#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Krtuworks.Internal
{
    /// <summary>
    /// The ids of the fixes the game was told for one kind of record (crash issues, bug reports), kept per player on the device.
    /// A look reads the record and picks the fixes to tell under the named section, lets the section go, tells the game, and takes the
    /// section again to record the ones the game took: no game code runs while the section is held. Within this process a fix being
    /// told is claimed, so a second look (or a callback that looks again) never tells it twice; two copies of the game that look at the
    /// same moment may each tell a fix once.
    /// </summary>
    internal sealed class ToldFixes
    {
        /// <summary>The most ids a record keeps.</summary>
        internal const int Kept = 200;

        readonly IKrtuStore store;
        readonly Func<string, string> keyOf;
        readonly object gate = new object();
        readonly HashSet<string> telling = new HashSet<string>();

        internal ToldFixes(IKrtuStore store, Func<string, string> keyOf)
        {
            this.store = store;
            this.keyOf = keyOf;
        }

        Task<IDisposable> HoldAsync(string who) => Locks.Take($"{keyOf(who)}:lock", store);

        /// <summary>This device keeps a record of the player's fixes from now on (an empty one when there is none).</summary>
        internal async Task KeepRecordAsync(string who)
        {
            using (await HoldAsync(who))
                if (await store.GetAsync(keyOf(who)) == null) await Json.Put(store, keyOf(who), new FixedState());
        }

        internal async Task<bool> HasRecordAsync(string who) => await store.GetAsync(keyOf(who)) != null;

        internal Task DropAsync(string who) => store.DeleteAsync(keyOf(who));

        /// <summary>
        /// `newlyFixed` gives the items to tell and the record as it should read; `tellOne` hands one to the game (true when the game took it,
        /// false when no one listens: it waits for the next look). Nothing is told when the player is no longer `stillTheirs`.
        /// </summary>
        internal async Task TellAsync<T>(string who, Func<bool> stillTheirs, Func<FixedState?, (List<T> Fixed, FixedState State)> newlyFixed, Func<T, string> idOf, Func<T, bool> tellOne)
        {
            var key = keyOf(who);
            var claimed = new List<string>();
            try
            {
                var fresh = new List<T>();
                using (await HoldAsync(who))
                {
                    var kept = await Json.Get<FixedState>(store, key);
                    // Another player came in while the record was read: the fixes are theirs to hear when they are back.
                    if (!stillTheirs()) return;
                    var (newly, state) = newlyFixed(kept);
                    // The first look of a player on this device only learns what was already fixed.
                    if (kept == null)
                    {
                        await Json.Put(store, key, state);
                        return;
                    }
                    lock (gate)
                    {
                        foreach (var item in newly)
                        {
                            var claim = key + "\n" + idOf(item);
                            if (!telling.Add(claim)) continue;
                            claimed.Add(claim);
                            fresh.Add(item);
                        }
                    }
                }
                var accepted = new List<string>();
                foreach (var item in fresh)
                {
                    try { if (tellOne(item)) accepted.Add(idOf(item)); }
                    catch (Exception) { /* the app's listener: the fix waits for the next look */ }
                }
                if (accepted.Count > 0) await RecordAsync(who, accepted);
            }
            finally
            {
                lock (gate)
                    foreach (var claim in claimed) telling.Remove(claim);
            }
        }

        /// <summary>Adds `accepted` to the record as it is now (a record that was erased meanwhile stays erased).</summary>
        async Task RecordAsync(string who, List<string> accepted)
        {
            using (await HoldAsync(who))
            {
                var current = await Json.Get<FixedState>(store, keyOf(who));
                if (current == null) return;
                await Json.Put(store, keyOf(who), new FixedState { Told = accepted.Concat(current.Told).Distinct().Take(Kept).ToList() });
            }
        }
    }
}
