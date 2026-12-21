#nullable enable
using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>
    /// The inventory copy kept on the device for a player, and the order of the requests that write it: each read or write takes
    /// a number when it is sent, and an answer replaces the copy only when its number is above the one the copy last took.
    /// </summary>
    internal sealed class EconomyCopy : PlayerData
    {
        /// <summary>A request whose end was never recorded (its process ended) stops counting as in flight after this long.</summary>
        const long FlightLifetimeMs = 120_000;

        readonly IKrtuStore store;
        readonly Resolved options;

        internal EconomyCopy(IKrtuStore store, Resolved options)
        {
            this.store = store;
            this.options = options;
        }

        internal string Key(string owner) => $"krtu:{options.ClientId}:economy:{owner}";

        /// <summary>The account is gone: the copy and everything kept beside it (request numbers, requests in flight, pending fills) go.</summary>
        internal override async Task DeleteAsync(string owner)
        {
            var key = Key(owner);
            using (await LockAsync(owner))
                await Erasing.EachAsync((await store.KeysAsync(key)).Where(name => name == key || name.StartsWith(key + ":", StringComparison.Ordinal)), store.DeleteAsync);
        }

        /// <summary>One section at a time per player for everything that writes the copy, the pending fills or the requests in flight.</summary>
        internal Task<IDisposable> LockAsync(string owner) => Locks.Take($"{Key(owner)}:lock", store);

        internal async Task<JObject?> KeptAsync(string owner)
        {
            var text = await store.GetAsync(Key(owner));
            if (text == null) return null;
            try { return JObject.Parse(text); }
            catch (JsonException) { return null; }
        }

        /// <summary>The season names of every language an answer was read in (each with the request number it came from), or null for a copy written before names were kept per language.</summary>
        async Task<JObject?> NamesAsync(string owner)
        {
            var text = await store.GetAsync($"{Key(owner)}:names");
            if (text == null) return null;
            try { return JObject.Parse(text); }
            catch (JsonException) { return null; }
        }

        string Tag => options.Locale ?? "";

        /// <summary>The kept copy as this client's language reads it: the copy's money, the season names of its own language.</summary>
        internal async Task<JObject> ShownAsync(string owner, JObject kept) => ShownWith(kept, await NamesAsync(owner));

        JObject ShownWith(JObject kept, JObject? names) => names == null ? kept : EconomySeasonNames.Apply(kept, names[Tag]?["seasons"] as JObject ?? new JObject());

        /// <summary>Writes the copy (the owner's lock is held).</summary>
        internal Task WriteKeptAsync(string owner, JObject kept) => store.SetAsync(Key(owner), kept.ToString(Formatting.None));

        /// <summary>The copy is marked to be read again: a view from before a commit the server may have made must not be built on.</summary>
        internal Task SetResyncAsync(string owner) => store.SetAsync($"{Key(owner)}:resync", "1");

        internal async Task<bool> NeedsResyncAsync(string owner) => await store.GetAsync($"{Key(owner)}:resync") != null;

        internal async Task MarkResyncAsync(string owner)
        {
            using (await LockAsync(owner))
            {
                if (await KeptAsync(owner) != null) await SetResyncAsync(owner);
            }
        }

        /// <summary>
        /// The next request number of <paramref name="owner"/>'s inventory reads and fills on this device: taken when the
        /// request is sent, so answers are ordered by when their requests started, not by when they came back. The request is
        /// also entered in the list of requests in flight kept in the store (shared by every client using it): two that overlap
        /// may have been committed by the server in either order (see <see cref="FinishAsync"/>).
        /// </summary>
        internal async Task<long> BeginAsync(string owner)
        {
            using (await LockAsync(owner))
            {
                var text = await store.GetAsync($"{Key(owner)}:seq");
                var next = (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0) + 1;
                await store.SetAsync($"{Key(owner)}:seq", next.ToString(CultureInfo.InvariantCulture));
                var now = options.WallClockMs();
                var flights = await FlightsAsync(owner);
                foreach (var other in flights.OfType<JObject>().ToList())
                {
                    if (!(other["at"] is JToken at && at.Type == JTokenType.Integer) || now - (long)at >= FlightLifetimeMs) other.Remove();
                    else other["overlapped"] = true;
                }
                flights.Add(new JObject { ["seq"] = next, ["at"] = now, ["overlapped"] = flights.Count > 0 });
                await store.SetAsync($"{Key(owner)}:flights", flights.ToString(Formatting.None));
                return next;
            }
        }

        async Task<JArray> FlightsAsync(string owner)
        {
            var text = await store.GetAsync($"{Key(owner)}:flights");
            try { return text == null ? new JArray() : JArray.Parse(text); }
            catch (JsonException) { return new JArray(); }
        }

        /// <summary>
        /// Takes request <paramref name="seq"/> out of the requests in flight. A successful write (<paramref name="succeeded"/>) marks
        /// every request still in flight as having had a write finish during it. A request whose entry is gone (another process
        /// without a shared lock overwrote the list, or the entry outlived its lifetime) is treated as overlapped
        /// and written over: the list cannot vouch for it.
        /// </summary>
        internal async Task<(bool Overlapped, bool Wrote)> FinishAsync(string owner, long seq, bool succeeded = false)
        {
            using (await LockAsync(owner)) return await LeaveAsync(owner, seq, succeeded);
        }

        /// <summary><see cref="FinishAsync"/> for a caller that holds the owner's lock already.</summary>
        internal async Task<(bool Overlapped, bool Wrote)> LeaveAsync(string owner, long seq, bool succeeded)
        {
            var flights = await FlightsAsync(owner);
            var mine = flights.OfType<JObject>().FirstOrDefault(f => (long?)f["seq"] == seq);
            mine?.Remove();
            if (succeeded) foreach (var other in flights.OfType<JObject>()) other["wrote"] = true;
            if (flights.Count == 0) await store.DeleteAsync($"{Key(owner)}:flights");
            else await store.SetAsync($"{Key(owner)}:flights", flights.ToString(Formatting.None));
            return mine == null ? (true, true) : ((bool?)mine["overlapped"] == true, (bool?)mine["wrote"] == true);
        }

        /// <summary>
        /// Writes what <paramref name="build"/> makes of the kept copy when the answer of request <paramref name="seq"/> is newer
        /// than the one the copy holds (the owner's lock is held); gives the copy as this client's language reads it. <paramref name="answer"/>: the
        /// server's answer of a read, whose season names are kept under this client's language even when the answer is too old to replace the copy; a fill's result has none.
        /// </summary>
        internal async Task<(JObject? Raw, bool Taken)> KeepLockedAsync(string owner, long seq, Func<JObject?, JObject?> build, bool carryResync, JObject? answer)
        {
            var kept = await KeptAsync(owner);
            var names = await NamesAsync(owner);
            var appliedText = await store.GetAsync($"{Key(owner)}:applied");
            var keptSeq = long.TryParse(appliedText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var applied) ? applied : 0;
            if (kept != null && keptSeq >= seq)
            {
                // a copy from before names were kept per language stays as it is: nothing says which language its names are in
                if (names != null && answer != null && ((long?)names[Tag]?["seq"] ?? 0) < seq)
                {
                    names[Tag] = new JObject { ["seq"] = seq, ["seasons"] = EconomySeasonNames.Of(answer) };
                    await store.SetAsync($"{Key(owner)}:names", names.ToString(Formatting.None));
                }
                return (ShownWith(kept, names), false);
            }
            var raw = build(kept);
            if (raw == null) return (null, false);
            if (answer != null)
            {
                names ??= new JObject();
                names[Tag] = new JObject { ["seq"] = seq, ["seasons"] = EconomySeasonNames.Of(answer) };
                await store.SetAsync($"{Key(owner)}:names", names.ToString(Formatting.None));
            }
            await WriteKeptAsync(owner, raw);
            await store.SetAsync($"{Key(owner)}:applied", seq.ToString(CultureInfo.InvariantCulture));
            if (!carryResync) await store.DeleteAsync($"{Key(owner)}:resync");
            return (answer != null ? raw : ShownWith(raw, names), true);
        }
    }
}
