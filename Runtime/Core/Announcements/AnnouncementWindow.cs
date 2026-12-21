#nullable enable
using Krtuworks.Internal;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>
    /// The window's pages at a cold launch and at a pause: the launch's own read, the server's popup read with the kept copy
    /// updated, and what this launch already offered and the player already looked at.
    /// </summary>
    internal sealed class AnnouncementWindow
    {
        /// <summary>How long a launch's own read may take to still open the window at the main menu.</summary>
        internal const int LaunchReadMs = 3_000;
        const long RecordKeepSeconds = 720L * 3600;

        sealed class LaunchRead
        {
            internal string Owner = "";
            internal long SentAt;
            internal long? ArrivedAt;
            internal Task<AnnouncementPopup?> Answer = Task.FromResult<AnnouncementPopup?>(null);
            internal bool Used;
        }

        readonly AnnouncementWire wire;
        readonly Api api;
        readonly AnnouncementCopies copies;
        readonly AnnouncementModule module;
        readonly AnnouncementTickets tickets;
        readonly AnnouncementBadges badges;
        readonly AnnouncementTiming timing;
        readonly Func<string?> subject;
        readonly Func<bool> gateClosed;
        readonly Func<bool> stopped;
        readonly Func<string, Task> arrive;
        readonly Func<string, Task<HashSet<string>>> closingIds;
        readonly object gate = new object();
        readonly Dictionary<string, HashSet<string>> launchOffered = new Dictionary<string, HashSet<string>>();
        (string Owner, Dictionary<string, (string ImpressionId, long SeenAt)> Seen)? window;
        LaunchRead? launch;
        bool launchDone;

        /// <param name="arrive">The player's arrival, which makes the launch read when the start did not.</param>
        /// <param name="closingIds">The announcements whose close or click waits to be sent.</param>
        internal AnnouncementWindow(AnnouncementWire wire, Api api, AnnouncementCopies copies, AnnouncementModule module, AnnouncementTickets tickets, AnnouncementBadges badges,
            AnnouncementTiming timing, Func<string?> subject, Func<bool> gateClosed, Func<bool> stopped, Func<string, Task> arrive, Func<string, Task<HashSet<string>>> closingIds)
        {
            this.wire = wire;
            this.api = api;
            this.copies = copies;
            this.module = module;
            this.tickets = tickets;
            this.badges = badges;
            this.timing = timing;
            this.subject = subject;
            this.gateClosed = gateClosed;
            this.stopped = stopped;
            this.arrive = arrive;
            this.closingIds = closingIds;
        }

        // ── The launch's read ──────────────────────────────────────────────

        /// <summary>The launch's first player: the launch read (the window's pages, sent beside the rest of the start; nothing waits for it).</summary>
        internal void BeginLaunchRead(string owner)
        {
            LaunchRead read;
            lock (gate)
            {
                if (launchDone || stopped()) return;
                launchDone = true;
                read = new LaunchRead { Owner = owner, SentAt = timing.ElapsedMs };
                launch = read;
            }
            read.Answer = Arrived(read, ReadAsync(owner));
        }

        async Task<AnnouncementPopup?> Arrived(LaunchRead read, Task<AnnouncementPopup?> answer)
        {
            try { return await answer; }
            catch (Exception) { return null; }
            finally { read.ArrivedAt = timing.ElapsedMs; }
        }

        AnnouncementPopup None() => new AnnouncementPopup { UnreadCount = badges.Count };

        /// <summary>
        /// The window's pages for now, in order; none means no window. The first call of the launch takes the launch's own
        /// read if it came within 3 seconds (it is waited for up to then): a later answer opens nothing at the main menu.
        /// Every later call is a new read (a natural pause: back to the main menu), with only announcements that were not a
        /// page yet in this launch. Empty while a gate screen is up, offline (the window never comes from the copy), with
        /// the module off, and for an announcement whose close waits to be sent.
        /// </summary>
        internal async Task<AnnouncementPopup> GetAsync()
        {
            var owner = subject();
            if (owner == null || stopped() || gateClosed() || module.IsOff) return None();
            bool started;
            lock (gate) started = launchDone;
            // Asked before the start reached it: this call makes the launch read.
            if (!started) await arrive(owner);
            var answer = await AnswerOfAsync(owner);
            if (answer == null || gateClosed() || subject() != owner || module.IsOff) return None();
            HashSet<string> shown;
            lock (gate) shown = launchOffered.TryGetValue(owner, out var s) ? new HashSet<string>(s) : new HashSet<string>();
            var closing = await closingIds(owner);
            return new AnnouncementPopup { Pages = answer.Pages.Where(p => !shown.Contains(p.Id) && !closing.Contains(p.Id)).ToList(), More = answer.More, UnreadCount = badges.Count };
        }

        /// <summary>The launch's read when it is this player's and still unused and in time, else a new read.</summary>
        async Task<AnnouncementPopup?> AnswerOfAsync(string owner)
        {
            LaunchRead? read;
            lock (gate)
            {
                read = launch;
                if (read != null && (read.Owner != owner || read.Used)) read = null;
                if (read != null) read.Used = true;
            }
            if (read == null) return await ReadAsync(owner);
            if (read.ArrivedAt.HasValue && read.ArrivedAt.Value - read.SentAt > LaunchReadMs) return await ReadAsync(owner);
            var left = read.SentAt + LaunchReadMs - timing.ElapsedMs;
            var answer = await timing.EndsWithin(read.Answer, left) ? await read.Answer : null;
            if (!read.ArrivedAt.HasValue || read.ArrivedAt.Value - read.SentAt > LaunchReadMs) answer = null;
            return answer;
        }

        // ── The server's popup read ────────────────────────────────────────

        /// <summary>The server's popup read for <paramref name="owner"/>, its copy updated; null without an answer (offline, unavailable, the module off).</summary>
        async Task<AnnouncementPopup?> ReadAsync(string owner)
        {
            if (module.IsOff) return null;
            await copies.LoadSharedAsync();
            var copy = await copies.LoadAsync(owner);
            var body = RequestBody(copy);
            var ticket = module.Ticket();
            var seq = await copies.NextSeq(owner);
            JObject json;
            try
            {
                var answer = await api.PlayerAsync("/v1/me/announcements/popup", new PlayerCall { Method = "POST", Owner = owner, Json = body });
                json = answer.Json ?? new JObject();
            }
            catch (KrtuworksException err)
            {
                if (err.Code == AnnouncementModule.DisabledCode) module.TakeDisabledAnswer(ticket);
                return null;
            }
            if (!module.Applies(ticket, true)) return null;
            await copies.TakeSettingsAsync(json);
            var result = await copies.EditAsync(owner, kept => Keep(kept, json, seq));
            if (result == null) return null;
            if (result.Value.Badge) badges.Set(owner, result.Value.Unread);
            // A read that started before the copy's newest one gives the caller nothing: its pages may have been withdrawn since.
            if (!result.Value.Newest) return null;
            var items = result.Value.Pages.Select(t => AnnouncementParse.ItemOf(t)).Where(i => i != null).Select(i => i!).ToList();
            tickets.Remember(owner, items);
            return new AnnouncementPopup { Pages = items, More = result.Value.More, UnreadCount = result.Value.Unread };
        }

        JObject RequestBody(AnnouncementCopy copy)
        {
            var now = timing.NowSeconds;
            // The whole record goes, newest first: only past recentMax (a broken or very long offline record) is it cut.
            var recent = new JArray(copy.Offered.Where(e => e.Value > now - RecordKeepSeconds).OrderByDescending(e => e.Value).Take(copies.RecentMax)
                .Select(e => new JObject { ["id"] = e.Key, ["at"] = e.Value }));
            var body = new JObject { ["platform"] = wire.Platform, ["recent"] = recent };
            wire.AddContext(body);
            if (copy.Popup != null && copy.Popup.Revision.Length > 0) body["knownRevision"] = copy.Popup.Revision;
            return body;
        }

        /// <summary>What the kept copy takes of a popup answer: null when it names a revision the copy does not hold.</summary>
        (JArray Pages, bool More, int Unread, bool Badge, bool Newest)? Keep(AnnouncementCopy kept, JObject json, long seq)
        {
            var unchanged = json["unchanged"]?.Type == JTokenType.Boolean && (bool)json["unchanged"]!;
            if (unchanged)
            {
                if (kept.Popup == null || kept.Popup.Revision != AnnouncementParse.Text(json["revision"])) return null;
                return (kept.Popup.Pages, kept.Popup.More, kept.UnreadCount, true, true);
            }
            var pages = json["pages"] as JArray ?? new JArray();
            var more = json["more"]?.Type == JTokenType.Boolean && (bool)json["more"]!;
            var newest = seq > kept.PopupSeq;
            if (newest)
            {
                kept.PopupSeq = seq;
                kept.Popup = new PopupCopy { Revision = AnnouncementParse.Text(json["revision"]), Pages = pages, More = more };
                kept.NextChangeAt = AnnouncementParse.TextOrNull(json["nextChangeAt"]);
            }
            var badge = false;
            if (seq > kept.UnreadSeq)
            {
                kept.UnreadSeq = seq;
                kept.UnreadCount = AnnouncementParse.Int(json["unreadCount"], 0);
                badge = true;
            }
            // Only the ids the server says ended for good leave the record; an end this device knew may have been moved.
            foreach (var id in (json["recentIgnored"] as JArray ?? new JArray()).Where(t => t.Type == JTokenType.String).Select(t => (string)t!)) kept.Offered.Remove(id);
            foreach (var old in kept.Offered.Where(e => e.Value <= timing.NowSeconds - RecordKeepSeconds).Select(e => e.Key).ToList()) kept.Offered.Remove(old);
            return (pages, more, kept.UnreadCount, badge, newest);
        }

        // ── What the window showed ─────────────────────────────────────────

        /// <summary>A window opens on these pages: each is a page of this launch, and its page views start empty.</summary>
        internal void Begin(string owner, List<string> ids)
        {
            lock (gate)
            {
                if (!launchOffered.TryGetValue(owner, out var shown)) launchOffered[owner] = shown = new HashSet<string>();
                foreach (var id in ids) shown.Add(id);
                window = (owner, new Dictionary<string, (string, long)>());
            }
        }

        /// <summary>Whether the open window is <paramref name="owner"/>'s and already holds all of these pages.</summary>
        internal bool IsOpenOn(string owner, IReadOnlyList<string> ids)
        {
            lock (gate) return window?.Owner == owner && launchOffered.TryGetValue(owner, out var shown) && ids.All(shown.Contains);
        }

        /// <summary>The player looks at a page: false when the page was already seen in this window.</summary>
        internal bool TrySee(string owner, string id, string impression, long now)
        {
            lock (gate)
            {
                if (window?.Owner != owner) window = (owner, new Dictionary<string, (string, long)>());
                if (window!.Value.Seen.ContainsKey(id)) return false;
                window.Value.Seen[id] = (impression, now);
                return true;
            }
        }

        internal (string ImpressionId, long SeenAt)? ViewOf(string owner, string id)
        {
            lock (gate) return window?.Owner == owner && window.Value.Seen.TryGetValue(id, out var seen) ? seen : ((string, long)?)null;
        }

        /// <summary>The window is over (it closed, or its player is gone).</summary>
        internal void End()
        {
            lock (gate) window = null;
        }
    }
}
