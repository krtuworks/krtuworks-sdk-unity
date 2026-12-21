#nullable enable
using Krtuworks.Internal;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Krtuworks
{
    /// <summary>What an open screen needs of the announcements it belongs to.</summary>
    internal interface IAnnouncementScreenHost
    {
        string? SubjectNow { get; }
        long ServerNowMs { get; }
        int RefreshSeconds { get; }
        bool ModuleIsOff { get; }
        Task MarkSeenAsync(string id, string surface);
        Task ClickAsync(string id, string surface);
        Task CloseAsync(IReadOnlyList<string> ids, string surface);
        Task<List<AnnouncementCheck>> CheckTicketsAsync(string owner, IReadOnlyList<(string Id, string Ticket, string Surface)> items, long? budgetMs, Action<List<AnnouncementCheck>> take);
        Task<AnnouncementInbox> GetInboxAsync();
        void ScreenClosed(AnnouncementScreen screen);
    }

    /// <summary>
    /// An open window or "Announcements" section. While it is open its announcements are checked by id every
    /// `openRefreshSeconds` (the first round at once), each round within `60 - openRefreshSeconds` seconds: a withdrawn,
    /// scheduled, ended or hidden one leaves the screen, a visible one takes its current text and button, one that could
    /// not be confirmed keeps its place with its button off. A button press asks the server first (at most 2 seconds) and
    /// opens at most once. Answers are applied per announcement, newest request first: an older answer never brings back
    /// what a newer one took away. A window may show an announcement withdrawn just before it opened until the first check
    /// (at once) takes it away; a press before that check waits for it.
    /// </summary>
    public sealed class AnnouncementScreen : IAnnouncementScreen
    {
        sealed class Entry
        {
            internal AnnouncementItem Item = new AnnouncementItem();
            /// <summary>The server confirmed it on this screen at least once: until then its button does nothing.</summary>
            internal bool Checked;
            internal bool Uncertain;
            internal int Applied;
        }

        /// <summary>A press waiting for the first check to decide its announcement.</summary>
        sealed class FirstCheckWaiter
        {
            internal string Id = "";
            internal readonly TaskCompletionSource<bool> Done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        readonly IAnnouncementScreenHost owner;
        readonly string subject;
        readonly List<Entry> entries;
        readonly Func<TimeSpan, CancellationToken, Task> delay;
        readonly object gate = new object();
        readonly CancellationTokenSource stop = new CancellationTokenSource();
        readonly List<FirstCheckWaiter> waiters = new List<FirstCheckWaiter>();
        readonly Stopwatch since = Stopwatch.StartNew();
        int requests;
        bool open = true;
        string? shown;
        int wakeups;
        /// <summary>A press already gave its action: a screen gives at most one.</summary>
        bool acted;
        bool fromCopy;

        /// <summary>True while the screen shows an offline copy (a section opened without an answer): cleared by the first successful read.</summary>
        public bool Stale
        {
            get { lock (gate) return fromCopy; }
        }

        /// <summary>`popup` (the window) or `inbox` (the "Announcements" section).</summary>
        public string Surface { get; }

        /// <summary>The screen's announcements changed (one left, a text or button changed, one became uncertain).</summary>
        public event Action? Changed;

        internal AnnouncementScreen(IAnnouncementScreenHost owner, string subject, string surface, IReadOnlyList<AnnouncementItem> items, bool stale, Func<TimeSpan, CancellationToken, Task> delay)
        {
            this.owner = owner;
            this.subject = subject;
            this.delay = delay;
            Surface = surface;
            entries = items.Select(i => new Entry { Item = i, Uncertain = stale }).ToList();
            fromCopy = stale;
        }

        /// <summary>The announcements on the screen now, in order.</summary>
        public List<AnnouncementItem> Items
        {
            get { lock (gate) return entries.Select(e => e.Item).ToList(); }
        }

        public bool IsOpen
        {
            get { lock (gate) return open; }
        }

        /// <summary>The page (window) or the announcement (section) the player has open now.</summary>
        public string? Current
        {
            get { lock (gate) return shown; }
        }

        /// <summary>True when the announcement could not be confirmed lately: show "may not be up to date", its button off.</summary>
        public bool Uncertain(string id)
        {
            lock (gate) return entries.FirstOrDefault(e => e.Item.Id == id)?.Uncertain ?? false;
        }

        /// <summary>The button to draw for the announcement now: none after its end or while it is uncertain.</summary>
        public AnnouncementButton? Button(string id)
        {
            Entry? entry;
            lock (gate) entry = entries.FirstOrDefault(e => e.Item.Id == id);
            if (entry == null || entry.Uncertain) return null;
            return AnnouncementParse.ButtonAt(entry.Item, owner.ServerNowMs);
        }

        /// <summary>True once a check of this screen confirmed the announcement (a press before that waits for it).</summary>
        public bool Confirmed(string id)
        {
            lock (gate) return entries.FirstOrDefault(e => e.Item.Id == id)?.Checked ?? false;
        }

        void Tell()
        {
            WakeWaiters(false);
            Listeners.Tell(Changed);
        }

        bool Decided(string id)
        {
            var entry = entries.FirstOrDefault(e => e.Item.Id == id);
            return !open || entry == null || entry.Checked || entry.Uncertain;
        }

        void WakeWaiters(bool all)
        {
            List<FirstCheckWaiter> ready;
            lock (gate) ready = waiters.Where(w => all || Decided(w.Id)).ToList();
            foreach (var waiter in ready) waiter.Done.TrySetResult(true);
        }

        /// <summary>Waits until a check decides <paramref name="id"/> (confirmed, uncertain or gone), the screen closes, or a round's budget passes.</summary>
        async Task FirstCheckAsync(string id)
        {
            var waiter = new FirstCheckWaiter { Id = id };
            lock (gate)
            {
                if (Decided(id)) return;
                waiters.Add(waiter);
            }
            using var timerStop = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            var timer = Swallow(delay(TimeSpan.FromMilliseconds((60 - owner.RefreshSeconds) * 1000L + AnnouncementChecks.PressCheckMs), timerStop.Token));
            await Task.WhenAny(waiter.Done.Task, timer);
            timerStop.Cancel();
            lock (gate) waiters.Remove(waiter);
        }

        /// <summary>The player is on this page (window: seen, once per page) or opened this announcement (section: read); null: the player left it.</summary>
        public void Show(string? id)
        {
            if (id == null)
            {
                // The player left it (back to the list): a press still waiting for its answer opens nothing.
                lock (gate) if (open) shown = null;
                return;
            }
            lock (gate)
            {
                if (!open || !entries.Any(e => e.Item.Id == id)) return;
                shown = id;
            }
            _ = Swallow(owner.MarkSeenAsync(id, Surface));
        }

        static async Task Swallow(Task work)
        {
            try { await work; }
            catch (Exception) { /* background work */ }
        }

        /// <summary>
        /// The player pressed the button of <paramref name="id"/>. The server is asked first (at most 2 seconds): the action
        /// comes back only while the announcement is still there with a button, the screen is still open and the player still
        /// on it, and with the button's CURRENT target. Null: open nothing; show "This announcement is no longer available"
        /// (or nothing for a screen that closed). A screen gives at most one action: the press that gets it closes the screen
        /// (a window also closes the pages looked at). A press before the screen's first check confirmed the announcement
        /// waits for that check (it leaves, turns uncertain or is confirmed), then asks as above. A press the server does
        /// not answer in time leaves the announcement uncertain: its button off until a round confirms it.
        /// </summary>
        public async Task<AnnouncementAction?> PressAsync(string id)
        {
            Entry? entry;
            int request;
            bool waitFirst;
            lock (gate)
            {
                entry = entries.FirstOrDefault(e => e.Item.Id == id);
                if (!open || acted || entry == null) return null;
                waitFirst = !entry.Checked;
            }
            if (Button(id) == null) return null;
            if (waitFirst)
            {
                await FirstCheckAsync(id);
                lock (gate)
                {
                    entry = entries.FirstOrDefault(e => e.Item.Id == id);
                    if (!open || acted || entry == null || !entry.Checked) return null;
                }
                if (Button(id) == null) return null;
            }
            lock (gate)
            {
                if (!open || acted) return null;
                request = ++requests;
            }
            AnnouncementCheck? answer = null;
            await owner.CheckTicketsAsync(subject, new[] { (id, entry.Item.Ticket, Surface) }, AnnouncementChecks.PressCheckMs, results =>
            {
                answer = results.FirstOrDefault(r => r.Id == id);
                if (answer != null) Apply(answer, request);
            });
            var checkedAnswer = answer;
            var turnedUncertain = false;
            lock (gate)
            {
                var still = entries.FirstOrDefault(e => e.Item.Id == id);
                if (checkedAnswer == null && open && still != null && still.Applied < request && !still.Uncertain)
                {
                    still.Uncertain = true;
                    turnedUncertain = true;
                }
            }
            if (turnedUncertain) Tell();
            if (owner.SubjectNow != subject || checkedAnswer == null || checkedAnswer.State != AnnouncementStates.Visible || checkedAnswer.Item == null) return null;
            AnnouncementButton? button;
            List<string> seen;
            // The action is taken and the screen closed in one step, before anything is awaited: no second press gets one.
            lock (gate)
            {
                if (!open || acted || shown != id) return null;
                // The action comes from the entry as the screen holds it now: a newer check that took the button off, changed its target
                // or made the announcement uncertain has already been applied, and this older answer must not open what it said.
                var current = entries.FirstOrDefault(e => e.Item.Id == id);
                if (current == null || current.Uncertain || !current.Checked || current.Applied < request) return null;
                button = AnnouncementParse.ButtonAt(current.Item, owner.ServerNowMs);
                if (button == null) return null;
                acted = true;
                open = false;
                seen = entries.Select(e => e.Item.Id).ToList();
            }
            stop.Cancel();
            WakeWaiters(true);
            owner.ScreenClosed(this);
            await Swallow(owner.ClickAsync(id, Surface));
            if (Surface == AnnouncementSurfaces.Popup) await Swallow(owner.CloseAsync(seen, AnnouncementSurfaces.Popup));
            if (owner.SubjectNow != subject) return null;
            return new AnnouncementAction { Id = id, Kind = button.Kind, Target = button.Target };
        }

        /// <summary>Closes the screen; a window closes the pages the player looked at.</summary>
        public void Close()
        {
            List<string> seen;
            lock (gate)
            {
                if (!open) return;
                seen = entries.Select(e => e.Item.Id).ToList();
            }
            Dispose();
            if (Surface == AnnouncementSurfaces.Popup) _ = Swallow(owner.CloseAsync(seen, AnnouncementSurfaces.Popup));
        }

        /// <summary>Stops without closing anything (another player came in, the SDK stopped).</summary>
        internal void Dispose()
        {
            lock (gate)
            {
                if (!open) return;
                open = false;
            }
            stop.Cancel();
            WakeWaiters(true);
            owner.ScreenClosed(this);
        }

        internal void Start() => _ = Swallow(Loop(Interlocked.Increment(ref wakeups), 0));

        /// <summary>The rounds: the first at once, each next one <c>openRefreshSeconds</c> after the previous one's start.</summary>
        async Task Loop(int wakeup, long firstDelayMs)
        {
            var wait = firstDelayMs;
            while (IsOpen && Volatile.Read(ref wakeups) == wakeup)
            {
                if (wait > 0)
                {
                    try { await delay(TimeSpan.FromMilliseconds(wait), stop.Token); }
                    catch (OperationCanceledException) { return; }
                }
                if (!IsOpen || Volatile.Read(ref wakeups) != wakeup) return;
                var started = since.ElapsedMilliseconds;
                await RoundAsync();
                wait = Math.Max(0, started + owner.RefreshSeconds * 1000L - since.ElapsedMilliseconds);
            }
        }

        /// <summary>One refresh round: uncertain ones asked first, all within the round's budget; what stays unanswered turns uncertain.</summary>
        public async Task RoundAsync()
        {
            if (!IsOpen || owner.ModuleIsOff) return;
            int request;
            List<(string, string, string)> order;
            lock (gate)
            {
                request = ++requests;
                order = entries.OrderByDescending(e => e.Uncertain).Select(e => (e.Item.Id, e.Item.Ticket, Surface)).ToList();
            }
            var answered = new HashSet<string>();
            try
            {
                await owner.CheckTicketsAsync(subject, order, (60 - owner.RefreshSeconds) * 1000L, results =>
                {
                    foreach (var r in results)
                    {
                        answered.Add(r.Id);
                        Apply(r, request);
                    }
                });
            }
            catch (KrtuworksException) { /* unanswered: below */ }
            var changed = false;
            lock (gate)
            {
                foreach (var e in entries.Where(e => !answered.Contains(e.Item.Id) && e.Applied < request && !e.Uncertain))
                {
                    e.Uncertain = true;
                    changed = true;
                }
            }
            if (changed) Tell();
        }

        void Apply(AnnouncementCheck result, int request)
        {
            lock (gate)
            {
                var index = entries.FindIndex(e => e.Item.Id == result.Id);
                if (index < 0 || !open) return;
                var entry = entries[index];
                if (request <= entry.Applied) return;
                entry.Applied = request;
                if (result.State == AnnouncementStates.Visible && result.Item != null)
                {
                    entry.Item = result.Item;
                    entry.Uncertain = false;
                    entry.Checked = true;
                }
                else if (result.State == AnnouncementStates.Deferred) entry.Uncertain = true;
                else
                {
                    entries.RemoveAt(index);
                    if (shown == result.Id) shown = null;
                }
            }
            Tell();
        }

        /// <summary>The module went off (the screen empties) or on again (checks resume).</summary>
        internal void ModuleChanged(bool on)
        {
            lock (gate)
            {
                if (!open) return;
                if (!on)
                {
                    entries.Clear();
                    shown = null;
                }
            }
            if (!on) Tell();
            else _ = Swallow(Loop(Interlocked.Increment(ref wakeups), 0));
        }

        /// <summary>An open section reads the inbox again (the app came back to the foreground).</summary>
        internal async Task ReloadAsync()
        {
            if (!IsOpen || Surface != AnnouncementSurfaces.Inbox) return;
            var fresh = await owner.GetInboxAsync();
            if (fresh.Stale) return;
            lock (gate)
            {
                if (!open) return;
                fromCopy = false;
                var request = ++requests;
                entries.Clear();
                entries.AddRange(fresh.Items.Select(i => new Entry { Item = i, Applied = request }));
                if (shown != null && !entries.Any(e => e.Item.Id == shown)) shown = null;
            }
            Tell();
            _ = Swallow(Loop(Interlocked.Increment(ref wakeups), 0));
        }
    }
}
