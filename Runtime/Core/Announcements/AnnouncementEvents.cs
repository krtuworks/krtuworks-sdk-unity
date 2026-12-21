#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>What the player did with announcements, as the queue kept on the device: written, sent in pieces, moved to a merged account.</summary>
    internal sealed class AnnouncementEvents
    {
        /// <summary>A `deferred` event waits this long before it is chosen again.</summary>
        internal const long DeferredWaitMs = 10 * 60_000;
        internal const int QueueMax = 100;

        internal sealed class Queued
        {
            [JsonProperty("entryId")] public string EntryId = "";
            [JsonProperty("owner")] public string Owner = "";
            [JsonProperty("madeMs")] public long MadeMs;
            [JsonProperty("id")] public string Id = "";
            [JsonProperty("ticket")] public string Ticket = "";
            [JsonProperty("type")] public string Type = "";
            [JsonProperty("surface")] public string Surface = "";
            [JsonProperty("impressionId")] public string ImpressionId = "";
            [JsonProperty("at")] public long At;
            [JsonProperty("seenAt")] public long? SeenAt;
            [JsonProperty("statsAllowed")] public bool StatsAllowed;
            [JsonProperty("consentVersion", NullValueHandling = NullValueHandling.Include)] public long? ConsentVersion;
            [JsonProperty("platform")] public string Platform = "";
            [JsonProperty("build")] public string Build = "";
            [JsonProperty("deferredUntil")] public long? DeferredUntil;
            /// <summary>The merged account the entry moved from: its ticket names that account, so one `unknown` is not final yet.</summary>
            [JsonProperty("mergedFrom")] public string? MergedFrom;
            /// <summary>The one retry after an `unknown` of a moved entry was used.</summary>
            [JsonProperty("unknownRetried")] public bool UnknownRetried;

            internal bool SameKind(Queued b) => Id == b.Id && Type == b.Type && Surface == b.Surface && Platform == b.Platform && Build == b.Build
                && StatsAllowed == b.StatsAllowed && ConsentVersion == b.ConsentVersion && Ticket == b.Ticket;
        }

        /// <summary>How one request of a flush ended: answered, to be tried again at once, or stopped for a reason.</summary>
        readonly struct Post
        {
            internal readonly JObject? Json;
            internal readonly bool Again;
            internal readonly string? StoppedBy;

            Post(JObject? json, bool again, string? stoppedBy)
            {
                Json = json;
                Again = again;
                StoppedBy = stoppedBy;
            }

            internal static Post Answered(JObject json) => new Post(json, false, null);
            internal static Post TryAgain() => new Post(null, true, null);
            internal static Post Stop(string reason) => new Post(null, false, reason);
        }

        readonly AnnouncementWire wire;
        readonly Api api;
        readonly IKrtuStore store;
        readonly AnnouncementCopies copies;
        readonly AnnouncementModule module;
        readonly AnnouncementBadges badges;
        readonly AnnouncementTickets tickets;
        readonly AnnouncementTiming timing;
        readonly QueueIsolation isolation = new QueueIsolation(QueueMax);
        readonly Func<string?> subject;
        readonly Func<bool> stopped;
        readonly Func<(bool StatsAllowed, long? ConsentVersion)> consent;
        readonly Action sendSoon;
        readonly Action<string> log;
        readonly SingleFlight<AnnouncementsFlushResult> flushing = new SingleFlight<AnnouncementsFlushResult>();

        internal AnnouncementEvents(AnnouncementWire wire, Api api, IKrtuStore store, AnnouncementCopies copies, AnnouncementModule module, AnnouncementBadges badges,
            AnnouncementTickets tickets, AnnouncementTiming timing, Func<string?> subject, Func<bool> stopped, Func<(bool StatsAllowed, long? ConsentVersion)> consent,
            Action sendSoon, Action<string> log)
        {
            this.wire = wire;
            this.api = api;
            this.store = store;
            this.copies = copies;
            this.module = module;
            this.badges = badges;
            this.tickets = tickets;
            this.timing = timing;
            this.subject = subject;
            this.stopped = stopped;
            this.consent = consent;
            this.sendSoon = sendSoon;
            this.log = log;
        }

        internal async Task<List<Queued>> EntriesAsync(string owner)
        {
            var output = new List<Queued>();
            foreach (var key in await store.KeysAsync(copies.QueuePrefix(owner)))
            {
                var entry = await Json.Get<Queued>(store, key);
                if (entry != null) output.Add(entry);
            }
            return output.OrderBy(e => e.MadeMs).ThenBy(e => e.EntryId, StringComparer.Ordinal).ToList();
        }

        /// <summary>How many events wait on this device for the signed-in player.</summary>
        internal async Task<int> WaitingAsync()
        {
            var owner = subject();
            return owner == null ? 0 : (await EntriesAsync(owner)).Count;
        }

        /// <summary>The announcements whose close or click waits to be sent.</summary>
        internal async Task<HashSet<string>> ClosingIdsAsync(string owner) =>
            new HashSet<string>((await EntriesAsync(owner)).Where(e => e.Type == "close" || e.Type == "click").Select(e => e.Id));

        /// <summary>
        /// The queue entry the queue may lose when it is full, in the order the three packages share: the oldest `offered`,
        /// else the oldest popup `seen` of an announcement with no close or click waiting. Null: none (a close or a click is
        /// never dropped for room).
        /// </summary>
        internal static Queued? Droppable(IReadOnlyList<Queued> entries)
        {
            var offered = entries.FirstOrDefault(e => e.Type == "offered");
            if (offered != null) return offered;
            var closing = new HashSet<string>(entries.Where(e => e.Type == "close" || e.Type == "click").Select(e => e.Id));
            return entries.FirstOrDefault(e => e.Type == "seen" && e.Surface == AnnouncementSurfaces.Popup && !closing.Contains(e.Id));
        }

        internal async Task QueueAsync(string owner, string id, string type, string surface, string impressionId, long at, long? seenAt)
        {
            var ticket = await tickets.TicketOf(owner, id);
            if (ticket == null)
            {
                log($"announcements: {type} of {id} not kept: the SDK has no ticket for it");
                return;
            }
            var (statsAllowed, consentVersion) = consent();
            var made = new Queued
            {
                Owner = owner, Id = id, Ticket = ticket, Type = type, Surface = surface, ImpressionId = impressionId, At = at, SeenAt = seenAt,
                StatsAllowed = statsAllowed, ConsentVersion = consentVersion, Platform = wire.Platform, Build = wire.Build,
            };
            var prefix = copies.QueuePrefix(owner);
            using (await Locks.Take($"{prefix}lock", store))
            {
                var entries = await EntriesAsync(owner);
                var same = entries.FirstOrDefault(e => e.SameKind(made));
                if (same != null)
                {
                    if (type == "seen" && at < same.At)
                    {
                        same.At = at;
                        await Json.Put(store, prefix + same.EntryId, same);
                    }
                    return;
                }
                if (entries.Count >= QueueMax)
                {
                    var lose = Droppable(entries);
                    if (lose == null)
                    {
                        log($"announcements: the event queue is full of closes and clicks; {type} of {id} was not kept");
                        return;
                    }
                    await store.DeleteAsync(prefix + lose.EntryId);
                }
                made.MadeMs = timing.NextStamp();
                made.EntryId = Ids.UuidV7();
                await Json.Put(store, prefix + made.EntryId, made);
            }
            sendSoon();
        }

        /// <summary>
        /// Sends the signed-in player's events in pieces of `eventsMax`, one request at a time, each piece of one platform and
        /// build. Final answers leave the queue; `deferred` stays and is not chosen for 10 minutes, so it never holds the
        /// entries behind it. Taken while the module is off as well.
        /// </summary>
        internal Task<AnnouncementsFlushResult> FlushAsync() => flushing.Run(SendOnce);

        async Task<AnnouncementsFlushResult> SendOnce()
        {
            var owner = subject();
            if (owner == null || stopped()) return new AnnouncementsFlushResult();
            await copies.LoadSharedAsync();
            AnnouncementsFlushResult result;
            using (await Locks.Take($"{copies.QueuePrefix(owner)}send", store)) result = await SendFor(owner);
            timing.SetWake(await NextWakeAsync());
            return result;
        }

        /// <summary>The earliest moment a deferred event or the rate limit's wait ends (device wall clock); null when nothing waits for one.</summary>
        async Task<long?> NextWakeAsync()
        {
            var owner = subject();
            if (owner == null) return null;
            var deferred = (await EntriesAsync(owner)).Where(e => e.DeferredUntil.HasValue).Select(e => e.DeferredUntil!.Value).ToList();
            return timing.NextWake(deferred);
        }

        async Task<AnnouncementsFlushResult> SendFor(string owner)
        {
            var result = new AnnouncementsFlushResult();
            // An entry is sent once per flush: one the server left unanswered waits for the next.
            var answered = new HashSet<string>();
            while (true)
            {
                long now = timing.Wall;
                if (timing.BackedOffAt(now))
                {
                    result.StoppedBy = "events_rate_limited";
                    return result;
                }
                var waiting = (await EntriesAsync(owner)).Where(e => !answered.Contains(e.EntryId) && (!e.DeferredUntil.HasValue || e.DeferredUntil.Value <= now)).ToList();
                // What the server refused alone goes after the rest.
                var ready = waiting.Where(e => !isolation.Suspected(e.EntryId)).Concat(waiting.Where(e => isolation.Suspected(e.EntryId))).ToList();
                if (ready.Count == 0) return result;
                var first = ready[0];
                var piece = ready.Where(e => e.Platform == first.Platform && e.Build == first.Build).Take(Math.Min(copies.EventsMax, isolation.Limit)).ToList();
                var body = BodyOf(first, piece);
                wire.AddContext(body);
                var ticket = module.Ticket();
                var seq = await copies.NextSeq(owner);
                var posted = await PostAsync(owner, piece, body, answered);
                if (posted.Again) continue;
                if (posted.StoppedBy != null)
                {
                    result.StoppedBy = posted.StoppedBy;
                    return result;
                }
                isolation.Served(piece.Select(e => e.EntryId));
                await ApplyResultsAsync(owner, piece, posted.Json!, answered, result);
                await TakeUnreadAsync(owner, posted.Json!, ticket, seq);
            }
        }

        static JObject BodyOf(Queued first, List<Queued> piece) => new JObject
        {
            ["platform"] = first.Platform,
            ["build"] = first.Build,
            ["events"] = new JArray(piece.Select(e =>
            {
                var wireEvent = new JObject
                {
                    ["entryId"] = e.EntryId, ["id"] = e.Id, ["ticket"] = e.Ticket, ["statsAllowed"] = e.StatsAllowed,
                    ["consentVersion"] = e.ConsentVersion.HasValue ? (JToken)e.ConsentVersion.Value : JValue.CreateNull(),
                    ["type"] = e.Type, ["surface"] = e.Surface, ["impressionId"] = e.ImpressionId, ["at"] = e.At,
                };
                if (e.SeenAt.HasValue) wireEvent["seenAt"] = e.SeenAt.Value;
                return wireEvent;
            })),
        };

        async Task<Post> PostAsync(string owner, List<Queued> piece, JObject body, HashSet<string> answered)
        {
            try
            {
                var answer = await api.PlayerAsync("/v1/me/announcements/events", new PlayerCall { Method = "POST", Owner = owner, Json = body });
                return Post.Answered(answer.Json ?? new JObject());
            }
            catch (KrtuworksException err)
            {
                return await RefusedAsync(owner, piece, err, answered);
            }
        }

        async Task<Post> RefusedAsync(string owner, List<Queued> piece, KrtuworksException err, HashSet<string> answered)
        {
            if (err.Status == 500 && !err.AuthLayer && !err.Waiting)
            {
                // An error of the server's own: send fewer at once, what it refused alone after the others, and give that up only when it keeps taking others.
                var verdict = isolation.Refused(piece.Select(e => e.EntryId).ToList());
                if (verdict == Refusal.GiveUp)
                {
                    log($"announcements: an event refused again and again ({err.Code}) and dropped");
                    await store.DeleteAsync(copies.QueuePrefix(owner) + piece[0].EntryId);
                    return Post.TryAgain();
                }
                if (verdict == Refusal.Split) return Post.TryAgain();
                if (verdict == Refusal.Park)
                {
                    foreach (var e in piece) answered.Add(e.EntryId);
                    return Post.TryAgain();
                }
            }
            if (err.Code == "too_many_events" && err.Details["eventsMax"]?.Type == JTokenType.Integer && (int)err.Details["eventsMax"]! >= 1)
            {
                await copies.SetEventsMaxAsync((int)err.Details["eventsMax"]!);
                return Post.TryAgain();
            }
            if (err.Status == 429)
            {
                timing.BackOff(timing.Wall + (long)(Math.Max(1, err.RetryAfter ?? 60) * 1000));
                return Post.Stop(err.Code);
            }
            if (err.KeepsQueued || err.Retryable || err.Status == 401 || err.Code == "account_deleted" || err.Code == "context_changed" || err.Code == "signed_out") return Post.Stop(err.Code);
            // The piece itself was refused (a malformed body): it would block every send after it.
            log($"announcements: {piece.Count} events refused ({err.Code}) and dropped");
            foreach (var e in piece) await store.DeleteAsync(copies.QueuePrefix(owner) + e.EntryId);
            return Post.TryAgain();
        }

        async Task ApplyResultsAsync(string owner, List<Queued> piece, JObject json, HashSet<string> answered, AnnouncementsFlushResult result)
        {
            var statusOf = new Dictionary<string, string>();
            foreach (var r in (json["results"] as JArray ?? new JArray()).OfType<JObject>()) statusOf[AnnouncementParse.Text(r["entryId"])] = AnnouncementParse.Text(r["status"]);
            var prefix = copies.QueuePrefix(owner);
            foreach (var e in piece)
            {
                answered.Add(e.EntryId);
                if (!statusOf.TryGetValue(e.EntryId, out var status)) continue;
                if (status == "unknown" && e.MergedFrom != null && !e.UnknownRetried)
                {
                    // Moved from a merged account: the server may not have followed the merge yet. Tried once more later.
                    e.UnknownRetried = true;
                    e.DeferredUntil = timing.Wall + DeferredWaitMs;
                    await Json.Put(store, prefix + e.EntryId, e);
                }
                else if (status == "ok" || status == "duplicate" || status == "unknown" || status == "closed")
                {
                    await store.DeleteAsync(prefix + e.EntryId);
                    if (status == "ok") result.Sent++;
                }
                else if (status == "deferred")
                {
                    e.DeferredUntil = timing.Wall + DeferredWaitMs;
                    await Json.Put(store, prefix + e.EntryId, e);
                }
            }
        }

        /// <summary>The events answer carries the badge: taken when it is the newest word on it and the module's state still agrees.</summary>
        async Task TakeUnreadAsync(string owner, JObject json, ModuleTicket ticket, long seq)
        {
            if (!(json["unreadCount"]?.Type == JTokenType.Integer && module.Applies(ticket, true) && !module.IsOff)) return;
            var count = (int)json["unreadCount"]!;
            var taken = await copies.EditAsync(owner, copy =>
            {
                if (seq <= copy.UnreadSeq) return false;
                copy.UnreadSeq = seq;
                copy.UnreadCount = count;
                return true;
            });
            if (taken) badges.Set(owner, count);
        }

        /// <summary>
        /// A merged account's queue moves to the player it was merged into (its tickets still hold there). The move can be cut
        /// and run again: an entry the target holds already is not added twice; the source goes last. Closes and clicks are
        /// never dropped by it, so the queue may hold more than 100 until they are sent.
        /// </summary>
        internal async Task MoveAsync(string from, string to)
        {
            var names = new[] { from, to }.OrderBy(n => n, StringComparer.Ordinal).ToArray();
            using (await Locks.Take($"{copies.QueuePrefix(names[0])}lock", store))
            using (await Locks.Take($"{copies.QueuePrefix(names[1])}lock", store))
            {
                var source = await EntriesAsync(from);
                if (source.Count == 0) return;
                var held = new HashSet<string>((await EntriesAsync(to)).Select(e => e.EntryId));
                foreach (var e in source.Where(e => !held.Contains(e.EntryId)))
                {
                    e.Owner = to;
                    e.MergedFrom ??= from;
                    await Json.Put(store, copies.QueuePrefix(to) + e.EntryId, e);
                }
                var all = await EntriesAsync(to);
                while (all.Count > QueueMax)
                {
                    var lose = Droppable(all);
                    if (lose == null) break;
                    await store.DeleteAsync(copies.QueuePrefix(to) + lose.EntryId);
                    all.Remove(lose);
                }
                foreach (var e in source) await store.DeleteAsync(copies.QueuePrefix(from) + e.EntryId);
            }
        }

        internal async Task DropAsync(string owner)
        {
            await Erasing.EachAsync(store.KeysAsync(copies.QueuePrefix(owner)), store.DeleteAsync);
        }
    }
}
