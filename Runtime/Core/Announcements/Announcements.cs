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
    /// The app's announcements (the rules of krtuworks-sdk-js/src/announcements.ts): the window's pages at a cold launch
    /// (<see cref="GetPopupAsync"/>), the "Announcements" section (<see cref="GetInboxAsync"/>), the unread badge, the open
    /// screen's checks and what the player did with them (an event queue kept on the device). The window comes once per
    /// launch, only from a read this launch made, never from the copy; a gate screen comes first.
    /// Each subject has its own class (copies, badges, window, inbox, checks, events, marks, screens); this one wires them.
    /// </summary>
    public sealed class Announcements : IAnnouncementScreenHost
    {
        /// <summary>How long a launch's own read may take to still open the window at the main menu.</summary>
        public const int LaunchReadMs = AnnouncementWindow.LaunchReadMs;
        /// <summary>How long a button press waits for the server's word before it does nothing.</summary>
        public const int PressCheckMs = AnnouncementChecks.PressCheckMs;
        /// <summary>A `deferred` event waits this long before it is chosen again.</summary>
        public const long DeferredWaitMs = AnnouncementEvents.DeferredWaitMs;
        public const int QueueMax = AnnouncementEvents.QueueMax;

        readonly Resolved opts;
        readonly Func<string?> subject;
        readonly AnnouncementCopies copies;
        readonly AnnouncementTiming timing;
        readonly AnnouncementModule module;
        readonly AnnouncementBadges badges;
        readonly AnnouncementTickets tickets;
        readonly AnnouncementEvents events;
        readonly AnnouncementWindow window;
        readonly AnnouncementInboxReads inbox;
        readonly AnnouncementMarks marks;
        readonly AnnouncementChecks checks;
        readonly AnnouncementScreens screens = new AnnouncementScreens();
        bool stopped;

        internal Announcements(Resolved opts, IKrtuStore store, Api api, Clock clock, Func<string?> subject, Func<string?> session, Func<bool> gateClosed,
            Func<bool> moduleInConfig, Func<(bool, long?)> consent, Action sendSoon, Action<string> log)
        {
            this.opts = opts;
            this.subject = subject;
            var wire = new AnnouncementWire(opts, session);
            copies = new AnnouncementCopies(store, opts.ClientId);
            timing = new AnnouncementTiming(clock, () => opts.WallClockMs(), (time, cancel) => opts.Delay(time, cancel));
            module = new AnnouncementModule(() => badges!.ForgetAll(), ReadWentOff);
            badges = new AnnouncementBadges(subject, () => module.IsOff);
            tickets = new AnnouncementTickets(copies);
            events = new AnnouncementEvents(wire, api, store, copies, module, badges, tickets, timing, subject, () => stopped, () => consent(), sendSoon, log);
            window = new AnnouncementWindow(wire, api, copies, module, tickets, badges, timing, subject, gateClosed, () => stopped, ArriveAsync, events.ClosingIdsAsync);
            inbox = new AnnouncementInboxReads(wire, api, copies, module, tickets, badges, timing, subject, () => stopped, moduleInConfig);
            marks = new AnnouncementMarks(subject, timing, copies, window, inbox, events);
            checks = new AnnouncementChecks(wire, api, copies, module, tickets, timing);
        }

        /// <summary>The badge changed (the unread announcements of the "Announcements" section).</summary>
        public event Action<int>? Changed
        {
            add => badges.Changed += value;
            remove => badges.Changed -= value;
        }

        /// <summary>The shared settings in force: a larger `settingsVersion` only (answers may arrive out of order).</summary>
        public AnnouncementSettings Settings => copies.Settings;

        /// <summary>The unread announcements of the "Announcements" section (0 while the module is off or nobody plays).</summary>
        public int UnreadCount => badges.Count;

        /// <summary>The button as it stands at <paramref name="nowMs"/> (server time): none after its end.</summary>
        public static AnnouncementButton? ButtonAt(AnnouncementItem item, long nowMs) => AnnouncementParse.ButtonAt(item, nowMs);

        // ── Reads ──────────────────────────────────────────────────────────

        /// <summary>
        /// The window's pages for now, in order; none means no window. The first call of the launch takes the launch's own
        /// read if it came within 3 seconds (it is waited for up to then): a later answer opens nothing at the main menu.
        /// Every later call is a new read (a natural pause: back to the main menu), with only announcements that were not a
        /// page yet in this launch. Empty while a gate screen is up, offline (the window never comes from the copy), with
        /// the module off, and for an announcement whose close waits to be sent.
        /// </summary>
        public Task<AnnouncementPopup> GetPopupAsync() => window.GetAsync();

        /// <summary>
        /// The "Announcements" section: at most the inbox size, newest first, closed ones included. Revalidated with the kept
        /// ETag. Without an answer the kept copy comes back <see cref="AnnouncementInbox.Stale"/> (none of its buttons work),
        /// less what passed its own end by now, and nothing once the copy is older than `offlineDays`.
        /// </summary>
        public Task<AnnouncementInbox> GetInboxAsync() => inbox.GetAsync();

        /// <summary>
        /// Asks the server about announcements on screen, by id, each on its own surface's rule (a list read is no proof of a
        /// withdrawal). Sent in pieces the server allows (`too_many_items` splits the rest in the same call). What was not
        /// answered within <paramref name="timeoutMs"/> (null: no limit) is left out of the result.
        /// </summary>
        public Task<List<AnnouncementCheck>> CheckAsync(IEnumerable<(string Id, string Surface)> items, int? timeoutMs = null)
        {
            var owner = subject() ?? throw new KrtuworksException("signed_out", "No player is signed in.");
            return checks.CheckAsync(owner, items, timeoutMs);
        }

        // ── Screens ────────────────────────────────────────────────────────

        /// <summary>
        /// Opens the window on <paramref name="pages"/> (one window, its pages a carousel): every page enters this device's
        /// record and an `offered` event is queued, the first page is seen (unless <paramref name="markFirstSeen"/> is false: the ready-made screens pass false and call <see cref="AnnouncementScreen.Show"/> when the first page is drawn, so a page that never reached the screen is never seen). The screen checks its announcements while it is
        /// open and asks the server before a button opens anything; <see cref="AnnouncementScreen.Close"/> closes the pages
        /// the player looked at.
        /// </summary>
        public AnnouncementScreen OpenWindow(IReadOnlyList<AnnouncementItem> pages, bool markFirstSeen = true)
        {
            var owner = subject() ?? throw new KrtuworksException("signed_out", "No player is signed in.");
            var screen = new AnnouncementScreen(this, owner, AnnouncementSurfaces.Popup, pages, false, opts.Delay);
            screens.Add(screen);
            window.Begin(owner, pages.Select(p => p.Id).ToList());
            _ = Background.Quietly(MarkOfferedAsync(pages.Select(p => p.Id).ToList()));
            if (pages.Count > 0 && markFirstSeen) screen.Show(pages[0].Id);
            screen.Start();
            return screen;
        }

        /// <summary>Opens the "Announcements" section on <paramref name="items"/> (a <see cref="GetInboxAsync"/> answer); <see cref="AnnouncementScreen.Show"/> opens one and reads it.</summary>
        public AnnouncementScreen OpenInbox(IReadOnlyList<AnnouncementItem> items, bool stale = false)
        {
            var owner = subject() ?? throw new KrtuworksException("signed_out", "No player is signed in.");
            var screen = new AnnouncementScreen(this, owner, AnnouncementSurfaces.Inbox, items, stale, opts.Delay);
            screens.Add(screen);
            if (!stale) screen.Start();
            return screen;
        }

        // ── What the player did ────────────────────────────────────────────

        /// <summary>
        /// The window opened with these pages: each enters this device's record (it is no page again here within its repeat
        /// time) and an `offered` event is queued. A page is not seen by being offered.
        /// </summary>
        public Task MarkOfferedAsync(IReadOnlyList<string> ids) => marks.OfferedAsync(ids);

        /// <summary>
        /// The player looked at one page of the window (`popup`, once per page and window) or opened one announcement in the
        /// "Announcements" section (`inbox`: it is read, and it never pops up again).
        /// </summary>
        public Task MarkSeenAsync(string id, string surface) => marks.SeenAsync(id, surface);

        /// <summary>The player pressed the announcement's button (after <see cref="CheckAsync"/> said it is still there). The window then closes.</summary>
        public Task ClickAsync(string id, string surface = AnnouncementSurfaces.Popup) => marks.ClickedAsync(id, surface);

        /// <summary>
        /// The window closed (any way: the close button, back, B, outside, a button that went somewhere): the pages the player
        /// looked at in it never pop up again for them. Pages never looked at are not closed.
        /// </summary>
        public Task CloseAsync(IReadOnlyList<string> ids, string surface = AnnouncementSurfaces.Popup) => marks.ClosedAsync(ids, surface);

        /// <summary>How many events wait on this device for the signed-in player.</summary>
        public Task<int> WaitingAsync() => events.WaitingAsync();

        /// <summary>
        /// Sends the signed-in player's events in pieces of `eventsMax`, one request at a time, each piece of one platform and
        /// build. Final answers leave the queue; `deferred` stays and is not chosen for 10 minutes, so it never holds the
        /// entries behind it. Taken while the module is off as well.
        /// </summary>
        public Task<AnnouncementsFlushResult> FlushAsync() => events.FlushAsync();

        // ── What the client tells ──────────────────────────────────────────

        /// <summary>A deferred event or the rate limit's wait is over: the client's tick sends now (one timer for them all).</summary>
        internal bool Due => timing.Due;

        /// <summary>A config read named the module's state (<c>ModuleOn("announcements")</c>).</summary>
        internal void ConfigRead(bool on)
        {
            var read = module.ConfigRead(on);
            if (read == ModuleRead.Unchanged) return;
            badges.Tell();
            if (read == ModuleRead.Confirmed) return;
            screens.ModuleChanged(on);
            // Back on: the badge and the inbox are read again in this run (no window outside a launch).
            if (on && subject() != null) _ = Background.Quietly(GetInboxAsync());
        }

        /// <summary>
        /// A player plays: the badge from the copy kept for them, and at the launch's first player the launch read (the
        /// window's pages, sent beside the rest of the start; nothing waits for it).
        /// </summary>
        internal async Task ArriveAsync(string owner)
        {
            await copies.LoadSharedAsync();
            if (!badges.Knows(owner))
            {
                var copy = await copies.LoadAsync(owner);
                badges.Seed(owner, copy.UnreadCount);
                tickets.Remember(owner, (copy.Popup?.Pages ?? new JArray()).Concat(copy.Inbox?.Items ?? new JArray()).Select(t => AnnouncementParse.ItemOf(t)).OfType<AnnouncementItem>());
            }
            if (owner == subject()) badges.Tell();
            window.BeginLaunchRead(owner);
        }

        /// <summary>Another player plays, or nobody: the open window and screens are theirs no more.</summary>
        internal void PlayerChanged()
        {
            window.End();
            screens.DisposeAll();
            badges.Tell();
        }

        /// <summary>The app came back to the foreground: an open "Announcements" section reads again.</summary>
        internal void Foreground()
        {
            if (stopped) return;
            foreach (var screen in screens.Now()) if (screen.Surface == AnnouncementSurfaces.Inbox) _ = Background.Quietly(screen.ReloadAsync());
        }

        /// <summary>
        /// A merged account's queue moves to the player it was merged into (its tickets still hold there), and so does this
        /// device's record of what was a page.
        /// </summary>
        internal async Task MoveAsync(string from, string to)
        {
            if (from == to) return;
            await events.MoveAsync(from, to);
            await copies.MergeRecordAsync(from, to);
        }

        /// <summary>The account is gone: its queue and copy go too.</summary>
        internal async Task DropAsync(string owner)
        {
            badges.Remove(owner);
            await Erasing.AllAsync(() => events.DropAsync(owner), () => copies.RemoveAsync(owner));
        }

        internal void Stop()
        {
            stopped = true;
            screens.DisposeAll();
        }

        void ReadWentOff()
        {
            badges.Tell();
            screens.ModuleChanged(false);
        }

        // ── What an open screen asks ───────────────────────────────────────

        string? IAnnouncementScreenHost.SubjectNow => subject();
        long IAnnouncementScreenHost.ServerNowMs => timing.ServerNowMs;
        int IAnnouncementScreenHost.RefreshSeconds => copies.RefreshSeconds;
        bool IAnnouncementScreenHost.ModuleIsOff => module.IsOff;
        void IAnnouncementScreenHost.ScreenClosed(AnnouncementScreen screen) => screens.Remove(screen);

        Task<List<AnnouncementCheck>> IAnnouncementScreenHost.CheckTicketsAsync(string owner, IReadOnlyList<(string Id, string Ticket, string Surface)> items, long? budgetMs, Action<List<AnnouncementCheck>> take) =>
            checks.CheckTicketsAsync(owner, items, budgetMs, take);
    }
}
