#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Krtuworks.Internal;

namespace Krtuworks
{
    /// <summary>What the player does with an announcement, written down: offered, seen, clicked, closed (each a queued event, the device's record and the read state on this device).</summary>
    internal sealed class AnnouncementMarks
    {
        readonly Func<string?> subject;
        readonly AnnouncementTiming timing;
        readonly AnnouncementCopies copies;
        readonly AnnouncementWindow window;
        readonly AnnouncementInboxReads inbox;
        readonly AnnouncementEvents events;

        internal AnnouncementMarks(Func<string?> subject, AnnouncementTiming timing, AnnouncementCopies copies, AnnouncementWindow window, AnnouncementInboxReads inbox, AnnouncementEvents events)
        {
            this.subject = subject;
            this.timing = timing;
            this.copies = copies;
            this.window = window;
            this.inbox = inbox;
            this.events = events;
        }

        /// <summary>
        /// The window opened with these pages: each enters this device's record (it is no page again here within its repeat
        /// time) and an `offered` event is queued. A page is not seen by being offered.
        /// </summary>
        internal async Task OfferedAsync(IReadOnlyList<string> ids)
        {
            var owner = subject();
            if (owner == null) return;
            var now = timing.NowSeconds;
            if (!window.IsOpenOn(owner, ids)) window.Begin(owner, ids.ToList());
            await copies.EditAsync(owner, copy =>
            {
                foreach (var id in ids) copy.Offered[id] = now;
                return true;
            });
            foreach (var id in ids) await events.QueueAsync(owner, id, "offered", AnnouncementSurfaces.Popup, Ids.UuidV4(), now, null);
        }

        /// <summary>
        /// The player looked at one page of the window (`popup`, once per page and window) or opened one announcement in the
        /// "Announcements" section (`inbox`: it is read, and it never pops up again).
        /// </summary>
        internal async Task SeenAsync(string id, string surface)
        {
            var owner = subject();
            if (owner == null) return;
            var now = timing.NowSeconds;
            var impression = Ids.UuidV4();
            if (surface == AnnouncementSurfaces.Popup)
            {
                if (!window.TrySee(owner, id, impression, now)) return;
            }
            else
            {
                inbox.RecordView(owner, id, impression, now);
                await inbox.ReadHereAsync(owner, new[] { id });
            }
            await events.QueueAsync(owner, id, "seen", surface, impression, now, null);
        }

        /// <summary>The player pressed the announcement's button (after a check said it is still there). The window then closes.</summary>
        internal async Task ClickedAsync(string id, string surface)
        {
            var owner = subject();
            if (owner == null) return;
            var now = timing.NowSeconds;
            var view = ViewOf(owner, id, surface) ?? (Ids.UuidV4(), now);
            await inbox.ReadHereAsync(owner, new[] { id });
            await events.QueueAsync(owner, id, "click", surface, view.ImpressionId, now, view.SeenAt);
        }

        /// <summary>
        /// The window closed (any way: the close button, back, B, outside, a button that went somewhere): the pages the player
        /// looked at in it never pop up again for them. Pages never looked at are not closed.
        /// </summary>
        internal async Task ClosedAsync(IReadOnlyList<string> ids, string surface)
        {
            var owner = subject();
            if (owner == null) return;
            var now = timing.NowSeconds;
            var closing = new List<(string Id, string ImpressionId, long SeenAt)>();
            foreach (var id in ids)
            {
                var view = ViewOf(owner, id, surface);
                if (view.HasValue) closing.Add((id, view.Value.ImpressionId, view.Value.SeenAt));
            }
            if (surface == AnnouncementSurfaces.Popup) window.End();
            if (closing.Count == 0) return;
            await inbox.ReadHereAsync(owner, closing.Select(c => c.Id).ToList());
            foreach (var c in closing) await events.QueueAsync(owner, c.Id, "close", surface, c.ImpressionId, now, c.SeenAt);
        }

        (string ImpressionId, long SeenAt)? ViewOf(string owner, string id, string surface) =>
            surface == AnnouncementSurfaces.Popup ? window.ViewOf(owner, id) : inbox.ViewOf(owner, id);
    }
}
