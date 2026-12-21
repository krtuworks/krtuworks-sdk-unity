#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Internal
{
    /// <summary>
    /// The impressions the network counted for banners, kept on the device under the account and session each was shown to until that account
    /// can send them: in reports of at most 1000 with an id of their own, so an answer that was lost is asked again with the same id and the same
    /// count and the server counts it once.
    /// </summary>
    internal sealed class AdsBannerLedger
    {
        /// <summary>The most impressions one report carries.</summary>
        internal const int ReportMax = 1000;
        /// <summary>How long counted impressions wait for their account to send them. The server judges the 7 days (it counts from the session's end, which this device may not know), so the device keeps a little longer and lets the server refuse.</summary>
        internal const long KeepMs = 14L * 24 * 60 * 60 * 1000;
        /// <summary>The most entries (an account's session and placement) the ledger stores; past it the oldest go.</summary>
        internal const int EntriesMax = 500;

        sealed class Debt
        {
            [JsonProperty("owner")] public string Owner = "";
            [JsonProperty("session")] public string Session = "";
            [JsonProperty("placement")] public string Placement = "";
            /// <summary>Counted and not yet put in a report.</summary>
            [JsonProperty("count")] public int Count;
            /// <summary>The report whose answer may have been lost: sent again with the same id and the same count until it is answered.</summary>
            [JsonProperty("reportId")] public string? ReportId;
            [JsonProperty("reportCount")] public int ReportCount;
            /// <summary>When the last impression was counted (wall clock, ms); 0 on an entry that was saved without it.</summary>
            [JsonProperty("at")] public long At;
        }

        readonly Resolved options;
        readonly IKrtuStore store;
        readonly Api api;
        readonly Func<string?> subject;
        readonly CancellationToken stop;

        internal AdsBannerLedger(Resolved options, IKrtuStore store, Api api, Func<string?> subject, CancellationToken stop)
        {
            this.options = options;
            this.store = store;
            this.api = api;
            this.subject = subject;
            this.stop = stop;
        }

        /// <summary>The ledger holds the lines of several owners in one record: an owner's erasure takes its lines out under the ledger's own lock.</summary>
        internal static readonly SharedOwnerRecord Lines = new SharedOwnerRecord("ads:banner", WithoutOwners);

        string Key => Lines.KeyOf(options.ClientId);

        /// <summary>One hold at a time on the ledger, in this process and in every process that shares the store: every change reads it and writes it back.</summary>
        async Task<IDisposable> HoldAsync()
        {
            stop.ThrowIfCancellationRequested();
            return await Locks.Take(Lines.LockOf(options.ClientId), store);
        }

        /// <summary>The ledger's text without the entries of the owners <paramref name="gone"/> says yes to; the text itself when none is theirs (or it cannot be read), null when no entry is left.</summary>
        static string? WithoutOwners(string raw, Func<string, bool> gone)
        {
            List<Debt>? ledger;
            try { ledger = JsonConvert.DeserializeObject<List<Debt>>(raw); }
            catch (JsonException) { return raw; }
            if (ledger == null) return raw;
            var kept = ledger.Where(d => !gone(d.Owner)).ToList();
            if (kept.Count == ledger.Count) return raw;
            return kept.Count == 0 ? null : JsonConvert.SerializeObject(kept);
        }

        /// <summary>The ledger as stored; one that cannot be read is empty.</summary>
        async Task<List<Debt>> LoadAsync()
        {
            var raw = await store.GetAsync(Key);
            if (raw == null) return new List<Debt>();
            try { return JsonConvert.DeserializeObject<List<Debt>>(raw) ?? new List<Debt>(); }
            catch (JsonException) { return new List<Debt>(); }
        }

        Task SaveAsync(List<Debt> ledger) =>
            ledger.Count == 0 ? store.DeleteAsync(Key) : store.SetAsync(Key, JsonConvert.SerializeObject(ledger));

        /// <summary>Drops the entries older than <see cref="KeepMs"/>, whoever they belong to; an entry saved without a time starts its keep now. True when the ledger changed.</summary>
        bool DropStale(List<Debt> ledger)
        {
            var now = options.WallClockMs();
            var changed = false;
            foreach (var debt in ledger.ToList())
            {
                if (debt.At == 0)
                {
                    debt.At = now;
                    changed = true;
                }
                else if (now - debt.At > KeepMs)
                {
                    ledger.Remove(debt);
                    changed = true;
                }
            }
            return changed;
        }

        /// <summary>Puts the impressions counted since the last take under the account and session the banner was shown to.</summary>
        internal async Task AddAsync(string owner, string session, string placement, int count)
        {
            using (await HoldAsync())
            {
                var ledger = await LoadAsync();
                var debt = ledger.FirstOrDefault(d => d.Owner == owner && d.Session == session && d.Placement == placement);
                if (debt == null)
                {
                    debt = new Debt { Owner = owner, Session = session, Placement = placement };
                    ledger.Add(debt);
                }
                debt.Count += count;
                debt.At = options.WallClockMs();
                while (ledger.Count > EntriesMax) ledger.Remove(ledger.Where(d => d != debt).OrderBy(d => d.At).First());
                await SaveAsync(ledger);
            }
        }

        /// <summary>
        /// Sends the counts of the player who plays now, each under the session that counted it. A report nobody answered (no answer, a server error,
        /// 408 or 429) stays for the next time, across a sign-out until its player signs in again, for up to two weeks; one the server refused otherwise
        /// is dropped, since the same count would be refused again.
        /// </summary>
        internal async Task ReportAsync()
        {
            var owner = subject();
            if (owner == null) return;
            using (await HoldAsync())
            {
                var ledger = await LoadAsync();
                if (DropStale(ledger)) await SaveAsync(ledger);
                foreach (var debt in ledger.Where(d => d.Owner == owner).ToList())
                {
                    if (!await SendDebtAsync(ledger, debt, owner)) return;
                    ledger.Remove(debt);
                    await SaveAsync(ledger);
                }
            }
        }

        /// <summary>One entry's counts in reports; false when a report nobody answered stops the send (it stays).</summary>
        async Task<bool> SendDebtAsync(List<Debt> ledger, Debt debt, string owner)
        {
            while (debt.ReportCount > 0 || debt.Count > 0)
            {
                if (debt.ReportCount == 0)
                {
                    debt.ReportCount = Math.Min(debt.Count, ReportMax);
                    debt.Count -= debt.ReportCount;
                    debt.ReportId = Ids.UuidV7();
                    await SaveAsync(ledger);
                }
                try
                {
                    await api.PlayerAsync("/v1/me/ads/banner/impressions", new PlayerCall
                    {
                        Method = "POST",
                        Owner = owner,
                        Json = new JObject { ["placement"] = debt.Placement, ["sessionId"] = debt.Session, ["count"] = debt.ReportCount, ["reportId"] = debt.ReportId },
                    });
                }
                catch (KrtuworksException err) when (err.Code == "context_changed" || err.Status == 0 || err.Status == 408 || err.Status == 429 || err.Status >= 500)
                {
                    await SaveAsync(ledger);
                    return false;
                }
                catch (KrtuworksException)
                {
                    // Refused: the same count would be refused again.
                }
                debt.ReportCount = 0;
                debt.ReportId = null;
            }
            return true;
        }
    }
}
