#nullable enable
using Krtuworks.Internal;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>The "Announcements" section: the inbox read with the kept copy's ETag, the copy shown offline, and what the player opened in it.</summary>
    internal sealed class AnnouncementInboxReads
    {
        readonly AnnouncementWire wire;
        readonly Api api;
        readonly AnnouncementCopies copies;
        readonly AnnouncementModule module;
        readonly AnnouncementTickets tickets;
        readonly AnnouncementBadges badges;
        readonly AnnouncementTiming timing;
        readonly Func<string?> subject;
        readonly Func<bool> stopped;
        readonly Func<bool> moduleInConfig;
        readonly object gate = new object();
        readonly Dictionary<string, (string Owner, string ImpressionId, long SeenAt)> views = new Dictionary<string, (string, string, long)>();

        internal AnnouncementInboxReads(AnnouncementWire wire, Api api, AnnouncementCopies copies, AnnouncementModule module, AnnouncementTickets tickets, AnnouncementBadges badges,
            AnnouncementTiming timing, Func<string?> subject, Func<bool> stopped, Func<bool> moduleInConfig)
        {
            this.wire = wire;
            this.api = api;
            this.copies = copies;
            this.module = module;
            this.tickets = tickets;
            this.badges = badges;
            this.timing = timing;
            this.subject = subject;
            this.stopped = stopped;
            this.moduleInConfig = moduleInConfig;
        }

        /// <summary>
        /// The "Announcements" section: at most the inbox size, newest first, closed ones included. Revalidated with the kept
        /// ETag. Without an answer the kept copy comes back <see cref="AnnouncementInbox.Stale"/> (none of its buttons work),
        /// less what passed its own end by now, and nothing once the copy is older than `offlineDays`.
        /// </summary>
        internal async Task<AnnouncementInbox> GetAsync()
        {
            var owner = subject();
            if (owner == null || stopped() || module.IsOff) return new AnnouncementInbox();
            await copies.LoadSharedAsync();
            var copy = await copies.LoadAsync(owner);
            var query = new Dictionary<string, string?> { ["platform"] = wire.Platform, ["locale"] = wire.Locale, ["session"] = wire.Session };
            var headers = new Dictionary<string, string>();
            var sentEtag = copy.Inbox?.Etag;
            if (!string.IsNullOrEmpty(sentEtag)) headers["if-none-match"] = sentEtag!;
            var ticket = module.Ticket();
            var seq = await copies.NextSeq(owner);
            Answer answer;
            try
            {
                answer = await api.PlayerAsync("/v1/me/announcements/inbox", new PlayerCall { Owner = owner, Query = query, Headers = headers, Accept = new[] { 304 } });
            }
            catch (KrtuworksException err)
            {
                if (err.Code == AnnouncementModule.DisabledCode)
                {
                    module.TakeDisabledAnswer(ticket);
                    return new AnnouncementInbox();
                }
                if (err.Code == "context_changed" || subject() != owner) return new AnnouncementInbox { UnreadCount = badges.Count };
                return Present(owner, await copies.LoadAsync(owner), true);
            }
            if (!module.Applies(ticket, true) || subject() != owner) return new AnnouncementInbox { UnreadCount = badges.Count };
            if (answer.Status == 304) return await Revalidated(owner, sentEtag, seq);
            return await Replaced(owner, answer, seq);
        }

        /// <summary>A 304: only the copy this request named is confirmed (a newer answer may have replaced it meanwhile).</summary>
        async Task<AnnouncementInbox> Revalidated(string owner, string? sentEtag, long seq)
        {
            var kept = await copies.EditAsync(owner, c =>
            {
                if (c.Inbox != null && c.Inbox.Etag == sentEtag && seq > c.InboxSeq)
                {
                    c.Inbox.ValidatedAt = timing.ServerNowMs;
                    c.InboxSeq = seq;
                }
                return c;
            });
            return Present(owner, kept, false);
        }

        async Task<AnnouncementInbox> Replaced(string owner, Answer answer, long seq)
        {
            var json = answer.Json ?? new JObject();
            await copies.TakeSettingsAsync(json);
            var badge = false;
            var fresh = await copies.EditAsync(owner, c =>
            {
                // A late older answer leaves the newer copy (no withdrawn item, no old badge comes back).
                if (seq > c.InboxSeq)
                {
                    c.InboxSeq = seq;
                    c.Inbox = new InboxCopy { Etag = answer.Raw.Header("etag") ?? "", Items = json["items"] as JArray ?? new JArray(), ValidatedAt = timing.ServerNowMs };
                }
                if (seq > c.UnreadSeq)
                {
                    c.UnreadSeq = seq;
                    c.UnreadCount = AnnouncementParse.Int(json["unreadCount"], 0);
                    badge = true;
                }
                return c;
            });
            if (badge) badges.Set(owner, fresh.UnreadCount);
            return Present(owner, fresh, false);
        }

        AnnouncementInbox Present(string owner, AnnouncementCopy copy, bool stale)
        {
            if (module.IsOff || (stale && !moduleInConfig())) return new AnnouncementInbox { Stale = stale };
            var inbox = copy.Inbox;
            var now = timing.ServerNowMs;
            if (inbox == null) return new AnnouncementInbox { UnreadCount = badges.Count, Stale = stale };
            if (stale && now - inbox.ValidatedAt > copies.OfflineDays * 86_400_000L) return new AnnouncementInbox { UnreadCount = badges.Count, Stale = stale };
            var items = new List<InboxAnnouncement>();
            foreach (var token in inbox.Items)
            {
                if (!(AnnouncementParse.ItemOf(token, true) is InboxAnnouncement item)) continue;
                if (stale && (AnnouncementParse.TimeOf(item.InboxUntil) ?? long.MaxValue) <= now) continue;
                if (stale) item.Button = AnnouncementParse.ButtonAt(item, now);
                items.Add(item);
            }
            tickets.Remember(owner, items);
            return new AnnouncementInbox { Items = items, UnreadCount = badges.Count, Stale = stale };
        }

        // ── What the player opened ─────────────────────────────────────────

        /// <summary>The player opened an announcement of the section.</summary>
        internal void RecordView(string owner, string id, string impression, long now)
        {
            lock (gate) views[id] = (owner, impression, now);
        }

        internal (string ImpressionId, long SeenAt)? ViewOf(string owner, string id)
        {
            lock (gate) return views.TryGetValue(id, out var view) && view.Owner == owner ? (view.ImpressionId, view.SeenAt) : ((string, long)?)null;
        }

        /// <summary>Read and closed on this device at once (the badge too), before the server's word.</summary>
        internal async Task ReadHereAsync(string owner, IReadOnlyCollection<string> ids)
        {
            var count = await copies.EditAsync(owner, copy =>
            {
                var dropped = 0;
                foreach (var raw in (copy.Inbox?.Items ?? new JArray()).OfType<JObject>())
                {
                    if (!ids.Contains(AnnouncementParse.Text(raw["id"]))) continue;
                    if (raw["read"]?.Type != JTokenType.Boolean || !(bool)raw["read"]!) dropped++;
                    raw["read"] = true;
                    raw["closed"] = true;
                }
                copy.UnreadCount = Math.Max(0, copy.UnreadCount - dropped);
                return dropped > 0 ? copy.UnreadCount : (int?)null;
            });
            if (!count.HasValue) return;
            badges.Set(owner, Math.Min(count.Value, badges.Held(owner, count.Value)));
        }
    }
}
