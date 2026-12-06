#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>Where an announcement shows: the window (`popup`) or the "Announcements" section (`inbox`).</summary>
    public static class AnnouncementSurfaces
    {
        public const string Popup = "popup";
        public const string Inbox = "inbox";
    }

    /// <summary>
    /// What <see cref="Announcements.CheckAsync"/> says about an announcement on screen. Visible: its current form.
    /// Hidden, withdrawn, scheduled (that surface's time has not begun), ended (that surface's time is over), unknown:
    /// take it off the screen. Deferred: keep it, its button off, ask again. A state this SDK does not know is taken off too.
    /// </summary>
    public static class AnnouncementStates
    {
        public const string Visible = "visible";
        public const string Hidden = "hidden";
        public const string Withdrawn = "withdrawn";
        public const string Scheduled = "scheduled";
        public const string Ended = "ended";
        public const string Unknown = "unknown";
        public const string Deferred = "deferred";
    }

    public sealed class AnnouncementImage
    {
        public string Url = "";
        public int Width;
        public int Height;
    }

    public sealed class AnnouncementButton
    {
        public string Label = "";
        /// <summary>`url`: an https address, opened only on a press, in the system browser. `deeplink`: the game's own text, opened by nothing.</summary>
        public string Kind = "";
        public string Target = "";
    }

    /// <summary>One announcement in the player's language. Body text is plain: keep its line breaks, add no markup.</summary>
    public class AnnouncementItem
    {
        public string Id = "";
        public string Title = "";
        public string Body = "";
        /// <summary>The language given: the exact tag asked for, else the language alone, else the announcement's default.</summary>
        public string Locale = "";
        public AnnouncementImage? Image;
        public AnnouncementButton? Button;
        public int Priority;
        public string StartsAt = "";
        /// <summary>The popup's end.</summary>
        public string EndsAt = "";
        public string InboxUntil = "";
        public string? ButtonUntil;
        public int RepeatHours = 24;
        /// <summary>The server's proof it gave this announcement to this player; the SDK sends it back with every event.</summary>
        public string Ticket = "";
    }

    public sealed class InboxAnnouncement : AnnouncementItem
    {
        public bool Read;
        public bool Closed;
        /// <summary>The popup's time is over; the announcement stays in the inbox until <see cref="AnnouncementItem.InboxUntil"/>.</summary>
        public bool PopupEnded;
    }

    public sealed class AnnouncementPopup
    {
        /// <summary>The window's pages, in order. None: no window.</summary>
        public List<AnnouncementItem> Pages = new List<AnnouncementItem>();
        /// <summary>More announcements wait for a later launch.</summary>
        public bool More;
        public int UnreadCount;
    }

    public sealed class AnnouncementInbox
    {
        public List<InboxAnnouncement> Items = new List<InboxAnnouncement>();
        public int UnreadCount;
        /// <summary>True for the copy kept on this device (no server answer now): it may not be current, and its buttons do not work.</summary>
        public bool Stale;
    }

    public sealed class AnnouncementCheck
    {
        public string Id = "";
        public string Surface = "";
        /// <summary>One of <see cref="AnnouncementStates"/>.</summary>
        public string State = "";
        public AnnouncementItem? Item;
    }

    /// <summary>What a button press may open; the game opens it (a URL in the system browser, a deeplink in its own way).</summary>
    public sealed class AnnouncementAction
    {
        public string Id = "";
        public string Kind = "";
        public string Target = "";
    }

    public sealed class AnnouncementSettings
    {
        public int OpenRefreshSeconds;
        public int OfflineDays;
        public long SettingsVersion;
    }

    public sealed class AnnouncementsFlushResult
    {
        public int Sent;
        public string? StoppedBy;
    }

    /// <summary>
    /// The app's announcements (the rules of krtuworks-sdk-js/src/announcements.ts): the window's pages at a cold launch
    /// (<see cref="GetPopupAsync"/>), the "Announcements" section (<see cref="GetInboxAsync"/>), the unread badge, the open
    /// screen's checks and what the player did with them (an event queue kept on the device). The window comes once per
    /// launch, only from a read this launch made, never from the copy; a gate screen comes first.
    /// </summary>
    public sealed class Announcements
    {
        /// <summary>How long a launch's own read may take to still open the window at the main menu.</summary>
        public const int LaunchReadMs = 3_000;
        /// <summary>How long a button press waits for the server's word before it does nothing.</summary>
        public const int PressCheckMs = 2_000;
        /// <summary>A `deferred` event waits this long before it is chosen again.</summary>
        public const long DeferredWaitMs = 10 * 60_000;
        public const int QueueMax = 100;
        const string ModuleOff = "module_disabled";
        const long RecordKeepSeconds = 720L * 3600;
        static readonly Regex LocaleTag = new Regex("^[A-Za-z]{2,3}(-[A-Za-z0-9]{1,8})*$");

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

        sealed class PopupCopy
        {
            [JsonProperty("revision")] public string Revision = "";
            [JsonProperty("pages")] public JArray Pages = new JArray();
            [JsonProperty("more")] public bool More;
        }

        sealed class InboxCopy
        {
            [JsonProperty("etag")] public string Etag = "";
            [JsonProperty("items")] public JArray Items = new JArray();
            [JsonProperty("validatedAt")] public long ValidatedAt;
        }

        sealed class Copy
        {
            [JsonProperty("popup")] public PopupCopy? Popup;
            [JsonProperty("inbox")] public InboxCopy? Inbox;
            [JsonProperty("unreadCount")] public int UnreadCount;
            [JsonProperty("nextChangeAt")] public string? NextChangeAt;
            /// <summary>This device's record of when each announcement was last a page here (unix seconds): `recent` of every read.</summary>
            [JsonProperty("offered")] public Dictionary<string, long> Offered = new Dictionary<string, long>();
            /// <summary>
            /// Request order on this device: each read takes the next number when it is sent, and an answer replaces a part of
            /// the copy only when its number is above the one that part last took. A late older answer changes nothing.
            /// </summary>
            [JsonProperty("seq")] public long Seq;
            [JsonProperty("popupSeq")] public long PopupSeq;
            [JsonProperty("inboxSeq")] public long InboxSeq;
            [JsonProperty("unreadSeq")] public long UnreadSeq;
        }

        sealed class Shared
        {
            [JsonProperty("openRefreshSeconds")] public int OpenRefreshSeconds = 50;
            [JsonProperty("offlineDays")] public int OfflineDays = 7;
            [JsonProperty("settingsVersion")] public long SettingsVersion;
            [JsonProperty("eventsMax")] public int EventsMax = 30;
            [JsonProperty("recentMax")] public int RecentMax = 1000;
        }

        sealed class LaunchRead
        {
            internal string Owner = "";
            internal long SentAt;
            internal long? ArrivedAt;
            internal Task<AnnouncementPopup?> Answer = Task.FromResult<AnnouncementPopup?>(null);
            internal bool Used;
        }

        readonly struct ModuleTicket
        {
            internal readonly int Generation;
            internal readonly bool Verified;
            internal ModuleTicket(int generation, bool verified)
            {
                Generation = generation;
                Verified = verified;
            }
        }

        readonly Resolved opts;
        readonly IKrtuStore store;
        readonly Api api;
        readonly Clock clock;
        readonly Func<string?> subject;
        readonly Func<string?> session;
        readonly Func<bool> gateClosed;
        readonly Func<bool> moduleInConfig;
        readonly Func<(bool StatsAllowed, long? ConsentVersion)> consent;
        readonly Action sendSoon;
        readonly Action<string> log;
        readonly Stopwatch since = Stopwatch.StartNew();
        readonly object gate = new object();
        readonly SingleFlight<AnnouncementsFlushResult> flushing = new SingleFlight<AnnouncementsFlushResult>();
        Shared shared = new Shared();
        bool sharedLoaded;
        readonly Dictionary<string, int> unread = new Dictionary<string, int>();
        readonly Dictionary<string, Dictionary<string, string>> tickets = new Dictionary<string, Dictionary<string, string>>();
        readonly Dictionary<string, HashSet<string>> launchOffered = new Dictionary<string, HashSet<string>>();
        (string Owner, Dictionary<string, (string ImpressionId, long SeenAt)> Seen)? window;
        readonly Dictionary<string, (string Owner, string ImpressionId, long SeenAt)> inboxViews = new Dictionary<string, (string, string, long)>();
        readonly List<AnnouncementScreen> screens = new List<AnnouncementScreen>();
        LaunchRead? launch;
        bool launchDone;
        // The module's state in this run: the kept config only says what an offline launch shows.
        bool moduleVerified;
        bool moduleOnByConfig = true;
        bool offByRead;
        int moduleGeneration;
        long backoffUntil;
        long lastMade;
        int maxItems = int.MaxValue;
        int? lastTold;
        long? wakeAt;
        bool stopped;

        /// <summary>The badge changed (the unread announcements of the "Announcements" section).</summary>
        public event Action<int>? Changed;

        internal Announcements(Resolved opts, IKrtuStore store, Api api, Clock clock, Func<string?> subject, Func<string?> session, Func<bool> gateClosed,
            Func<bool> moduleInConfig, Func<(bool, long?)> consent, Action sendSoon, Action<string> log)
        {
            this.opts = opts;
            this.store = store;
            this.api = api;
            this.clock = clock;
            this.subject = subject;
            this.session = session;
            this.gateClosed = gateClosed;
            this.moduleInConfig = moduleInConfig;
            this.consent = consent;
            this.sendSoon = sendSoon;
            this.log = log;
        }

        // ── Keys and the copy ──────────────────────────────────────────────

        string CopyKey(string owner) => $"krtu:{opts.ClientId}:announcements:{owner}";
        string QueuePrefix(string owner) => $"{CopyKey(owner)}:q:";
        string SharedKey => $"krtu:{opts.ClientId}:announcements-settings";
        long NowSeconds => clock.ServerNowMs / 1000;
        long Wall => opts.WallClockMs();

        async Task<Copy> LoadCopy(string owner) => await Json.Get<Copy>(store, CopyKey(owner)) ?? new Copy();

        /// <summary>One read-modify-write of the copy at a time.</summary>
        async Task<T> EditCopy<T>(string owner, Func<Copy, T> edit)
        {
            using (await Locks.Take($"{CopyKey(owner)}:lock"))
            {
                var copy = await LoadCopy(owner);
                var result = edit(copy);
                await Json.Put(store, CopyKey(owner), copy);
                return result;
            }
        }

        async Task LoadShared()
        {
            if (sharedLoaded) return;
            sharedLoaded = true;
            var kept = await Json.Get<Shared>(store, SharedKey);
            if (kept != null && kept.SettingsVersion >= shared.SettingsVersion) shared = kept;
        }

        /// <summary>The shared settings in force: a larger `settingsVersion` only (answers may arrive out of order).</summary>
        public AnnouncementSettings Settings => new AnnouncementSettings { OpenRefreshSeconds = shared.OpenRefreshSeconds, OfflineDays = shared.OfflineDays, SettingsVersion = shared.SettingsVersion };

        internal int RefreshSeconds => shared.OpenRefreshSeconds;

        async Task TakeSettings(JObject json)
        {
            await LoadShared();
            long? version = json["settingsVersion"]?.Type == JTokenType.Integer ? (long)json["settingsVersion"]! : (long?)null;
            var eventsMax = Int(json["eventsMax"], 0);
            var recentMax = Int(json["recentMax"], 0);
            var news = (version.HasValue && version.Value > shared.SettingsVersion) || (eventsMax >= 1 && eventsMax != shared.EventsMax) || (recentMax >= 1 && recentMax != shared.RecentMax);
            if (!news) return;
            await SaveShared(stored =>
            {
                if (version.HasValue && version.Value > stored.SettingsVersion)
                {
                    stored.SettingsVersion = version.Value;
                    stored.OpenRefreshSeconds = Math.Min(50, Math.Max(10, Int(json["openRefreshSeconds"], 50)));
                    stored.OfflineDays = Math.Max(1, Int(json["offlineDays"], 7));
                }
                if (eventsMax >= 1) stored.EventsMax = eventsMax;
                if (recentMax >= 1) stored.RecentMax = recentMax;
            });
        }

        /// <summary>
        /// One change of the shared settings at a time: the stored record is read again under the lock and changed there, so
        /// the values only ever move to a larger version, whatever this instance held.
        /// </summary>
        async Task SaveShared(Action<Shared> change)
        {
            using (await Locks.Take($"{SharedKey}:lock"))
            {
                var stored = await Json.Get<Shared>(store, SharedKey) ?? new Shared();
                if (stored.SettingsVersion < shared.SettingsVersion)
                {
                    stored.SettingsVersion = shared.SettingsVersion;
                    stored.OpenRefreshSeconds = shared.OpenRefreshSeconds;
                    stored.OfflineDays = shared.OfflineDays;
                }
                change(stored);
                await Json.Put(store, SharedKey, stored);
                shared = stored;
            }
        }

        /// <summary>The next request number of <paramref name="owner"/>'s reads on this device (see Copy.Seq).</summary>
        Task<long> NextSeq(string owner) => EditCopy(owner, copy => ++copy.Seq);

        static int Int(JToken? token, int fallback) => token?.Type == JTokenType.Integer ? (int)token : token?.Type == JTokenType.Float ? (int)(double)token : fallback;
        static string Text(JToken? token) => token?.Type == JTokenType.String ? (string)token! : "";
        static string? TextOrNull(JToken? token) => token?.Type == JTokenType.String ? (string?)token : null;

        /// <summary>Reads one announcement as the server sent it; one without an id or ticket is no announcement.</summary>
        internal static AnnouncementItem? ItemOf(JToken? token, bool inbox = false)
        {
            if (!(token is JObject raw)) return null;
            var id = Text(raw["id"]);
            var ticket = Text(raw["ticket"]);
            if (id.Length == 0 || ticket.Length == 0) return null;
            AnnouncementItem item = inbox
                ? new InboxAnnouncement { Read = raw["read"]?.Type == JTokenType.Boolean && (bool)raw["read"]!, Closed = raw["closed"]?.Type == JTokenType.Boolean && (bool)raw["closed"]!, PopupEnded = raw["popupEnded"]?.Type == JTokenType.Boolean && (bool)raw["popupEnded"]! }
                : new AnnouncementItem();
            item.Id = id;
            item.Ticket = ticket;
            item.Title = Text(raw["title"]);
            item.Body = Text(raw["body"]);
            item.Locale = Text(raw["locale"]);
            if (raw["image"] is JObject image && Text(image["url"]).Length > 0) item.Image = new AnnouncementImage { Url = Text(image["url"]), Width = Int(image["width"], 0), Height = Int(image["height"], 0) };
            if (raw["button"] is JObject button)
            {
                var kind = Text(button["kind"]);
                if ((kind == "url" || kind == "deeplink") && Text(button["target"]).Length > 0) item.Button = new AnnouncementButton { Label = Text(button["label"]), Kind = kind, Target = Text(button["target"]) };
            }
            item.Priority = Int(raw["priority"], 0);
            item.StartsAt = Text(raw["startsAt"]);
            item.EndsAt = Text(raw["endsAt"]);
            item.InboxUntil = Text(raw["inboxUntil"]);
            item.ButtonUntil = TextOrNull(raw["buttonUntil"]);
            item.RepeatHours = Int(raw["repeatHours"], 24);
            return item;
        }

        static long? TimeOf(string? iso) =>
            !string.IsNullOrEmpty(iso) && DateTimeOffset.TryParse(iso, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at)
                ? at.ToUnixTimeMilliseconds() : (long?)null;

        /// <summary>The button as it stands at <paramref name="nowMs"/> (server time): none after its end.</summary>
        public static AnnouncementButton? ButtonAt(AnnouncementItem item, long nowMs)
        {
            if (item.Button == null) return null;
            var until = TimeOf(item.ButtonUntil);
            return until.HasValue && nowMs >= until.Value ? null : item.Button;
        }

        void Remember(string owner, IEnumerable<AnnouncementItem> items)
        {
            lock (gate)
            {
                if (!tickets.TryGetValue(owner, out var map)) tickets[owner] = map = new Dictionary<string, string>();
                foreach (var item in items) map[item.Id] = item.Ticket;
            }
        }

        async Task<string?> TicketOf(string owner, string id)
        {
            lock (gate)
            {
                if (tickets.TryGetValue(owner, out var map) && map.TryGetValue(id, out var known)) return known;
            }
            var copy = await LoadCopy(owner);
            var raw = (copy.Popup?.Pages ?? new JArray()).Concat(copy.Inbox?.Items ?? new JArray()).OfType<JObject>().FirstOrDefault(r => Text(r["id"]) == id);
            var ticket = raw == null ? "" : Text(raw["ticket"]);
            return ticket.Length > 0 ? ticket : null;
        }

        // ── The module switch ──────────────────────────────────────────────

        /// <summary>Off: the reads answered `module_disabled` since the last config read, or the config read in this run says off.</summary>
        internal bool ModuleIsOff
        {
            get { lock (gate) return offByRead || (moduleVerified && !moduleOnByConfig); }
        }

        ModuleTicket TicketNow()
        {
            lock (gate) return new ModuleTicket(moduleGeneration, moduleVerified);
        }

        /// <summary>
        /// Whether an answer sent under <paramref name="ticket"/> may be applied: none from before a real change of the module's
        /// state; one sent before this run's first config read only when it agrees with what that read said.
        /// </summary>
        bool Applies(ModuleTicket ticket, bool sawOn)
        {
            lock (gate)
            {
                if (ticket.Generation != moduleGeneration) return false;
                if (!ticket.Verified && moduleVerified) return sawOn == moduleOnByConfig;
                return true;
            }
        }

        /// <summary>A config read named the module's state (<c>ModuleOn("announcements")</c>).</summary>
        internal void ConfigRead(bool on)
        {
            bool changed;
            lock (gate)
            {
                offByRead = false;
                if (!moduleVerified)
                {
                    // The first read of this run confirms the state: it is no change.
                    moduleVerified = true;
                    moduleOnByConfig = on;
                    changed = false;
                }
                else if (on == moduleOnByConfig) return;
                else
                {
                    moduleOnByConfig = on;
                    moduleGeneration++;
                    if (!on) ForgetBadges();
                    changed = true;
                }
            }
            TellUnread();
            if (!changed) return;
            foreach (var screen in ScreensNow()) screen.ModuleChanged(on);
            // Back on: the badge and the inbox are read again in this run (no window outside a launch).
            if (on && subject() != null) _ = Quietly(GetInboxAsync());
        }

        void ForgetBadges()
        {
            foreach (var owner in unread.Keys.ToList()) unread[owner] = 0;
        }

        void MarkOffByRead()
        {
            lock (gate)
            {
                offByRead = true;
                ForgetBadges();
            }
            TellUnread();
            foreach (var screen in ScreensNow()) screen.ModuleChanged(false);
        }

        List<AnnouncementScreen> ScreensNow()
        {
            lock (gate) return screens.ToList();
        }

        static async Task Quietly(Task work)
        {
            try { await work; }
            catch (Exception) { /* background work */ }
        }

        // ── The badge ──────────────────────────────────────────────────────

        /// <summary>The unread announcements of the "Announcements" section (0 while the module is off or nobody plays).</summary>
        public int UnreadCount
        {
            get
            {
                var owner = subject();
                if (owner == null || ModuleIsOff) return 0;
                lock (gate) return unread.TryGetValue(owner, out var n) ? n : 0;
            }
        }

        void TellUnread()
        {
            var value = UnreadCount;
            lock (gate)
            {
                if (lastTold == value) return;
                lastTold = value;
            }
            try { Changed?.Invoke(value); }
            catch (Exception) { /* the app's listener */ }
        }

        void SetUnread(string owner, int value)
        {
            lock (gate) unread[owner] = Math.Max(0, value);
            if (owner == subject()) TellUnread();
        }

        // ── A player's arrival ─────────────────────────────────────────────

        /// <summary>
        /// A player plays: the badge from the copy kept for them, and at the launch's first player the launch read (the
        /// window's pages, sent beside the rest of the start; nothing waits for it).
        /// </summary>
        internal async Task ArriveAsync(string owner)
        {
            await LoadShared();
            bool known;
            lock (gate) known = unread.ContainsKey(owner);
            if (!known)
            {
                var copy = await LoadCopy(owner);
                lock (gate)
                {
                    if (!unread.ContainsKey(owner)) unread[owner] = copy.UnreadCount;
                }
                Remember(owner, (copy.Popup?.Pages ?? new JArray()).Concat(copy.Inbox?.Items ?? new JArray()).Select(t => ItemOf(t)).OfType<AnnouncementItem>());
            }
            if (owner == subject()) TellUnread();
            LaunchRead read;
            lock (gate)
            {
                if (launchDone || stopped) return;
                launchDone = true;
                read = new LaunchRead { Owner = owner, SentAt = since.ElapsedMilliseconds };
                launch = read;
            }
            read.Answer = Arrived(read, ReadPopupAsync(owner));
        }

        async Task<AnnouncementPopup?> Arrived(LaunchRead read, Task<AnnouncementPopup?> answer)
        {
            try { return await answer; }
            catch (Exception) { return null; }
            finally { read.ArrivedAt = since.ElapsedMilliseconds; }
        }

        /// <summary>Another player plays, or nobody: the open window and screens are theirs no more.</summary>
        internal void PlayerChanged()
        {
            lock (gate) window = null;
            foreach (var screen in ScreensNow()) screen.Dispose();
            TellUnread();
        }

        // ── Reads ──────────────────────────────────────────────────────────

        string? LocaleNow => opts.Locale != null && LocaleTag.IsMatch(opts.Locale) ? opts.Locale : null;

        /// <summary>The server's popup read for <paramref name="owner"/>, its copy updated; null without an answer (offline, unavailable, the module off).</summary>
        async Task<AnnouncementPopup?> ReadPopupAsync(string owner)
        {
            if (ModuleIsOff) return null;
            await LoadShared();
            var copy = await LoadCopy(owner);
            var now = NowSeconds;
            // The whole record goes, newest first: only past recentMax (a broken or very long offline record) is it cut.
            var recent = new JArray(copy.Offered.Where(e => e.Value > now - RecordKeepSeconds).OrderByDescending(e => e.Value).Take(shared.RecentMax)
                .Select(e => new JObject { ["id"] = e.Key, ["at"] = e.Value }));
            var body = new JObject { ["platform"] = opts.Platform, ["recent"] = recent };
            if (LocaleNow != null) body["locale"] = LocaleNow;
            var ses = session();
            if (ses != null) body["session"] = ses;
            if (copy.Popup != null && copy.Popup.Revision.Length > 0) body["knownRevision"] = copy.Popup.Revision;
            var ticket = TicketNow();
            var seq = await NextSeq(owner);
            JObject json;
            try
            {
                var answer = await api.PlayerAsync("/v1/me/announcements/popup", new PlayerCall { Method = "POST", Owner = owner, Json = body });
                json = answer.Json ?? new JObject();
            }
            catch (KrtuworksException err)
            {
                if (err.Code == ModuleOff && Applies(ticket, false)) MarkOffByRead();
                return null;
            }
            if (!Applies(ticket, true)) return null;
            await TakeSettings(json);
            var unchanged = json["unchanged"]?.Type == JTokenType.Boolean && (bool)json["unchanged"]!;
            var result = await EditCopy<(JArray Pages, bool More, int Unread, bool Badge, bool Newest)?>(owner, kept =>
            {
                if (unchanged)
                {
                    if (kept.Popup == null || kept.Popup.Revision != Text(json["revision"])) return null;
                    return (kept.Popup.Pages, kept.Popup.More, kept.UnreadCount, true, true);
                }
                var pages = json["pages"] as JArray ?? new JArray();
                var more = json["more"]?.Type == JTokenType.Boolean && (bool)json["more"]!;
                var newest = seq > kept.PopupSeq;
                if (newest)
                {
                    kept.PopupSeq = seq;
                    kept.Popup = new PopupCopy { Revision = Text(json["revision"]), Pages = pages, More = more };
                    kept.NextChangeAt = TextOrNull(json["nextChangeAt"]);
                }
                var badge = false;
                if (seq > kept.UnreadSeq)
                {
                    kept.UnreadSeq = seq;
                    kept.UnreadCount = Int(json["unreadCount"], 0);
                    badge = true;
                }
                // Only the ids the server says ended for good leave the record; an end this device knew may have been moved.
                foreach (var id in (json["recentIgnored"] as JArray ?? new JArray()).Where(t => t.Type == JTokenType.String).Select(t => (string)t!)) kept.Offered.Remove(id);
                foreach (var old in kept.Offered.Where(e => e.Value <= NowSeconds - RecordKeepSeconds).Select(e => e.Key).ToList()) kept.Offered.Remove(old);
                return (pages, more, kept.UnreadCount, badge, newest);
            });
            if (result == null) return null;
            if (result.Value.Badge) SetUnread(owner, result.Value.Unread);
            // A read that started before the copy's newest one gives the caller nothing: its pages may have been withdrawn since.
            if (!result.Value.Newest) return null;
            var items = result.Value.Pages.Select(t => ItemOf(t)).Where(i => i != null).Select(i => i!).ToList();
            Remember(owner, items);
            return new AnnouncementPopup { Pages = items, More = result.Value.More, UnreadCount = result.Value.Unread };
        }

        AnnouncementPopup None() => new AnnouncementPopup { UnreadCount = UnreadCount };

        /// <summary>
        /// The window's pages for now, in order; none means no window. The first call of the launch takes the launch's own
        /// read if it came within 3 seconds (it is waited for up to then): a later answer opens nothing at the main menu.
        /// Every later call is a new read (a natural pause: back to the main menu), with only announcements that were not a
        /// page yet in this launch. Empty while a gate screen is up, offline (the window never comes from the copy), with
        /// the module off, and for an announcement whose close waits to be sent.
        /// </summary>
        public async Task<AnnouncementPopup> GetPopupAsync()
        {
            var owner = subject();
            if (owner == null || stopped || gateClosed() || ModuleIsOff) return None();
            bool started;
            lock (gate) started = launchDone;
            // Asked before the start reached it: this call makes the launch read.
            if (!started) await ArriveAsync(owner);
            AnnouncementPopup? answer;
            LaunchRead? read;
            lock (gate)
            {
                read = launch;
                if (read != null && (read.Owner != owner || read.Used)) read = null;
                if (read != null) read.Used = true;
            }
            if (read != null)
            {
                if (read.ArrivedAt.HasValue && read.ArrivedAt.Value - read.SentAt > LaunchReadMs) answer = await ReadPopupAsync(owner);
                else
                {
                    var left = read.SentAt + LaunchReadMs - since.ElapsedMilliseconds;
                    answer = await EndsWithin(read.Answer, left) ? await read.Answer : null;
                    if (!read.ArrivedAt.HasValue || read.ArrivedAt.Value - read.SentAt > LaunchReadMs) answer = null;
                }
            }
            else answer = await ReadPopupAsync(owner);
            if (answer == null || gateClosed() || subject() != owner || ModuleIsOff) return None();
            HashSet<string> shown;
            lock (gate) shown = launchOffered.TryGetValue(owner, out var s) ? new HashSet<string>(s) : new HashSet<string>();
            var closing = new HashSet<string>((await EntriesAsync(owner)).Where(e => e.Type == "close" || e.Type == "click").Select(e => e.Id));
            return new AnnouncementPopup { Pages = answer.Pages.Where(p => !shown.Contains(p.Id) && !closing.Contains(p.Id)).ToList(), More = answer.More, UnreadCount = UnreadCount };
        }

        /// <summary>Whether the task ends within <paramref name="ms"/> (it runs on either way); waits through the SDK's own delay.</summary>
        async Task<bool> EndsWithin(Task task, long ms)
        {
            if (task.IsCompleted) return true;
            if (ms <= 0) return false;
            using var cancel = new CancellationTokenSource();
            var wait = opts.Delay(TimeSpan.FromMilliseconds(ms), cancel.Token);
            var first = await Task.WhenAny(task, wait);
            cancel.Cancel();
            _ = Quietly(wait);
            return first == task;
        }

        /// <summary>
        /// The "Announcements" section: at most the inbox size, newest first, closed ones included. Revalidated with the kept
        /// ETag. Without an answer the kept copy comes back <see cref="AnnouncementInbox.Stale"/> (none of its buttons work),
        /// less what passed its own end by now, and nothing once the copy is older than `offlineDays`.
        /// </summary>
        public async Task<AnnouncementInbox> GetInboxAsync()
        {
            var owner = subject();
            if (owner == null || stopped || ModuleIsOff) return new AnnouncementInbox();
            await LoadShared();
            var copy = await LoadCopy(owner);
            var query = new Dictionary<string, string?> { ["platform"] = opts.Platform, ["locale"] = LocaleNow, ["session"] = session() };
            var headers = new Dictionary<string, string>();
            var sentEtag = copy.Inbox?.Etag;
            if (!string.IsNullOrEmpty(sentEtag)) headers["if-none-match"] = sentEtag!;
            var ticket = TicketNow();
            var seq = await NextSeq(owner);
            Answer answer;
            try
            {
                answer = await api.PlayerAsync("/v1/me/announcements/inbox", new PlayerCall { Owner = owner, Query = query, Headers = headers, Accept = new[] { 304 } });
            }
            catch (KrtuworksException err)
            {
                if (err.Code == ModuleOff)
                {
                    if (Applies(ticket, false)) MarkOffByRead();
                    return new AnnouncementInbox();
                }
                if (err.Code == "context_changed" || subject() != owner) return new AnnouncementInbox { UnreadCount = UnreadCount };
                return InboxView(owner, await LoadCopy(owner), true);
            }
            if (!Applies(ticket, true) || subject() != owner) return new AnnouncementInbox { UnreadCount = UnreadCount };
            if (answer.Status == 304)
            {
                // Only the copy this request named is confirmed: a newer answer may have replaced it meanwhile.
                var kept = await EditCopy(owner, c =>
                {
                    if (c.Inbox != null && c.Inbox.Etag == sentEtag && seq > c.InboxSeq)
                    {
                        c.Inbox.ValidatedAt = clock.ServerNowMs;
                        c.InboxSeq = seq;
                    }
                    return c;
                });
                return InboxView(owner, kept, false);
            }
            var json = answer.Json ?? new JObject();
            await TakeSettings(json);
            var badge = false;
            var fresh = await EditCopy(owner, c =>
            {
                // A late older answer leaves the newer copy (no withdrawn item, no old badge comes back).
                if (seq > c.InboxSeq)
                {
                    c.InboxSeq = seq;
                    c.Inbox = new InboxCopy { Etag = answer.Raw.Header("etag") ?? "", Items = json["items"] as JArray ?? new JArray(), ValidatedAt = clock.ServerNowMs };
                }
                if (seq > c.UnreadSeq)
                {
                    c.UnreadSeq = seq;
                    c.UnreadCount = Int(json["unreadCount"], 0);
                    badge = true;
                }
                return c;
            });
            if (badge) SetUnread(owner, fresh.UnreadCount);
            return InboxView(owner, fresh, false);
        }

        AnnouncementInbox InboxView(string owner, Copy copy, bool stale)
        {
            if (ModuleIsOff || (stale && !moduleInConfig())) return new AnnouncementInbox { Stale = stale };
            var inbox = copy.Inbox;
            var now = clock.ServerNowMs;
            if (inbox == null) return new AnnouncementInbox { UnreadCount = UnreadCount, Stale = stale };
            if (stale && now - inbox.ValidatedAt > shared.OfflineDays * 86_400_000L) return new AnnouncementInbox { UnreadCount = UnreadCount, Stale = stale };
            var items = new List<InboxAnnouncement>();
            foreach (var token in inbox.Items)
            {
                if (!(ItemOf(token, true) is InboxAnnouncement item)) continue;
                if (stale && (TimeOf(item.InboxUntil) ?? long.MaxValue) <= now) continue;
                if (stale) item.Button = ButtonAt(item, now);
                items.Add(item);
            }
            Remember(owner, items);
            return new AnnouncementInbox { Items = items, UnreadCount = UnreadCount, Stale = stale };
        }

        /// <summary>
        /// Asks the server about announcements on screen, by id, each on its own surface's rule (a list read is no proof of a
        /// withdrawal). Sent in pieces the server allows (`too_many_items` splits the rest in the same call). What was not
        /// answered within <paramref name="timeoutMs"/> (null: no limit) is left out of the result.
        /// </summary>
        public async Task<List<AnnouncementCheck>> CheckAsync(IEnumerable<(string Id, string Surface)> items, int? timeoutMs = null)
        {
            var owner = subject() ?? throw new KrtuworksException("signed_out", "No player is signed in.");
            var asked = new List<(string Id, string Ticket, string Surface)>();
            foreach (var (id, surface) in items)
            {
                var ticket = await TicketOf(owner, id);
                if (ticket != null) asked.Add((id, ticket, surface));
            }
            return await CheckTicketsAsync(owner, asked, timeoutMs, _ => { });
        }

        internal async Task<List<AnnouncementCheck>> CheckTicketsAsync(string owner, IReadOnlyList<(string Id, string Ticket, string Surface)> items, long? budgetMs, Action<List<AnnouncementCheck>> take)
        {
            var started = since.ElapsedMilliseconds;
            var output = new List<AnnouncementCheck>();
            var rest = items.ToList();
            var ticket = TicketNow();
            while (rest.Count > 0)
            {
                if (ModuleIsOff) break;
                long? left = budgetMs.HasValue ? budgetMs.Value - (since.ElapsedMilliseconds - started) : (long?)null;
                if (left.HasValue && left.Value <= 0) break;
                int size;
                lock (gate) size = Math.Min(maxItems, rest.Count);
                var piece = rest.Take(size).ToList();
                var body = new JObject
                {
                    ["platform"] = opts.Platform,
                    ["items"] = new JArray(piece.Select(p => new JObject { ["id"] = p.Id, ["ticket"] = p.Ticket, ["surface"] = p.Surface })),
                };
                if (LocaleNow != null) body["locale"] = LocaleNow;
                var ses = session();
                if (ses != null) body["session"] = ses;
                var call = api.PlayerAsync("/v1/me/announcements/check", new PlayerCall { Method = "POST", Owner = owner, Json = body });
                JObject json;
                try
                {
                    if (left.HasValue && !await EndsWithin(call, left.Value))
                    {
                        _ = Quietly(call);
                        break;
                    }
                    json = (await call).Json ?? new JObject();
                }
                catch (KrtuworksException err)
                {
                    if (err.Code == "too_many_items" && err.Details["maxItems"]?.Type == JTokenType.Integer && (int)err.Details["maxItems"]! >= 1)
                    {
                        // The limit fell: the rest goes in smaller pieces, in this same round.
                        lock (gate) maxItems = (int)err.Details["maxItems"]!;
                        continue;
                    }
                    if (err.Code == ModuleOff && Applies(ticket, false)) MarkOffByRead();
                    break;
                }
                if (!Applies(ticket, true)) break;
                await TakeSettings(json);
                var results = (json["items"] as JArray ?? new JArray()).OfType<JObject>().Select(r =>
                {
                    var state = Text(r["state"]);
                    return new AnnouncementCheck { Id = Text(r["id"]), Surface = Text(r["surface"]) == AnnouncementSurfaces.Inbox ? AnnouncementSurfaces.Inbox : AnnouncementSurfaces.Popup, State = state, Item = state == AnnouncementStates.Visible ? ItemOf(r["item"]) : null };
                }).ToList();
                Remember(owner, results.Where(r => r.Item != null).Select(r => r.Item!));
                output.AddRange(results);
                take(results);
                rest = rest.Skip(piece.Count).ToList();
            }
            return output;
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
            lock (gate) screens.Add(screen);
            BeginWindow(owner, pages.Select(p => p.Id).ToList());
            _ = Quietly(MarkOfferedAsync(pages.Select(p => p.Id).ToList()));
            if (pages.Count > 0 && markFirstSeen) screen.Show(pages[0].Id);
            screen.Start();
            return screen;
        }

        /// <summary>Opens the "Announcements" section on <paramref name="items"/> (a <see cref="GetInboxAsync"/> answer); <see cref="AnnouncementScreen.Show"/> opens one and reads it.</summary>
        public AnnouncementScreen OpenInbox(IReadOnlyList<AnnouncementItem> items, bool stale = false)
        {
            var owner = subject() ?? throw new KrtuworksException("signed_out", "No player is signed in.");
            var screen = new AnnouncementScreen(this, owner, AnnouncementSurfaces.Inbox, items, stale, opts.Delay);
            lock (gate) screens.Add(screen);
            if (!stale) screen.Start();
            return screen;
        }

        internal void ScreenClosed(AnnouncementScreen screen)
        {
            lock (gate) screens.Remove(screen);
        }

        internal string? SubjectNow => subject();
        internal long ServerNowMs => clock.ServerNowMs;

        /// <summary>The app came back to the foreground: deferred events that are due go, an open "Announcements" section reads again.</summary>
        internal void Foreground()
        {
            if (stopped) return;
            foreach (var screen in ScreensNow()) if (screen.Surface == AnnouncementSurfaces.Inbox) _ = Quietly(screen.ReloadAsync());
        }

        /// <summary>The earliest moment a deferred event or the rate limit's wait ends (device wall clock); null when nothing waits for one.</summary>
        async Task<long?> NextWakeAsync()
        {
            var owner = subject();
            if (owner == null) return null;
            var times = (await EntriesAsync(owner)).Where(e => e.DeferredUntil.HasValue).Select(e => e.DeferredUntil!.Value).ToList();
            lock (gate)
            {
                if (backoffUntil > Wall) times.Add(backoffUntil);
            }
            return times.Count == 0 ? (long?)null : times.Min();
        }

        // ── Events ─────────────────────────────────────────────────────────

        void BeginWindow(string owner, List<string> ids)
        {
            lock (gate)
            {
                if (!launchOffered.TryGetValue(owner, out var shown)) launchOffered[owner] = shown = new HashSet<string>();
                foreach (var id in ids) shown.Add(id);
                window = (owner, new Dictionary<string, (string, long)>());
            }
        }

        /// <summary>
        /// The window opened with these pages: each enters this device's record (it is no page again here within its repeat
        /// time) and an `offered` event is queued. A page is not seen by being offered.
        /// </summary>
        public async Task MarkOfferedAsync(IReadOnlyList<string> ids)
        {
            var owner = subject();
            if (owner == null) return;
            var now = NowSeconds;
            bool open;
            lock (gate) open = window?.Owner == owner && launchOffered.TryGetValue(owner, out var shown) && ids.All(shown.Contains);
            if (!open) BeginWindow(owner, ids.ToList());
            await EditCopy(owner, copy =>
            {
                foreach (var id in ids) copy.Offered[id] = now;
                return true;
            });
            foreach (var id in ids) await QueueAsync(owner, id, "offered", AnnouncementSurfaces.Popup, Ids.UuidV4(), now, null);
        }

        /// <summary>
        /// The player looked at one page of the window (`popup`, once per page and window) or opened one announcement in the
        /// "Announcements" section (`inbox`: it is read, and it never pops up again).
        /// </summary>
        public async Task MarkSeenAsync(string id, string surface)
        {
            var owner = subject();
            if (owner == null) return;
            var now = NowSeconds;
            var impression = Ids.UuidV4();
            if (surface == AnnouncementSurfaces.Popup)
            {
                lock (gate)
                {
                    if (window?.Owner != owner) window = (owner, new Dictionary<string, (string, long)>());
                    if (window!.Value.Seen.ContainsKey(id)) return;
                    window.Value.Seen[id] = (impression, now);
                }
            }
            else
            {
                lock (gate) inboxViews[id] = (owner, impression, now);
                await ReadHereAsync(owner, new[] { id });
            }
            await QueueAsync(owner, id, "seen", surface, impression, now, null);
        }

        /// <summary>The player pressed the announcement's button (after <see cref="CheckAsync"/> said it is still there). The window then closes.</summary>
        public async Task ClickAsync(string id, string surface = AnnouncementSurfaces.Popup)
        {
            var owner = subject();
            if (owner == null) return;
            var now = NowSeconds;
            var view = ViewOf(owner, id, surface) ?? (Ids.UuidV4(), now);
            await ReadHereAsync(owner, new[] { id });
            await QueueAsync(owner, id, "click", surface, view.ImpressionId, now, view.SeenAt);
        }

        /// <summary>
        /// The window closed (any way: the close button, back, B, outside, a button that went somewhere): the pages the player
        /// looked at in it never pop up again for them. Pages never looked at are not closed.
        /// </summary>
        public async Task CloseAsync(IReadOnlyList<string> ids, string surface = AnnouncementSurfaces.Popup)
        {
            var owner = subject();
            if (owner == null) return;
            var now = NowSeconds;
            var closing = new List<(string Id, string ImpressionId, long SeenAt)>();
            foreach (var id in ids)
            {
                var view = ViewOf(owner, id, surface);
                if (view.HasValue) closing.Add((id, view.Value.ImpressionId, view.Value.SeenAt));
            }
            if (surface == AnnouncementSurfaces.Popup)
            {
                lock (gate) window = null;
            }
            if (closing.Count == 0) return;
            await ReadHereAsync(owner, closing.Select(c => c.Id).ToList());
            foreach (var c in closing) await QueueAsync(owner, c.Id, "close", surface, c.ImpressionId, now, c.SeenAt);
        }

        (string ImpressionId, long SeenAt)? ViewOf(string owner, string id, string surface)
        {
            lock (gate)
            {
                if (surface == AnnouncementSurfaces.Popup)
                    return window?.Owner == owner && window.Value.Seen.TryGetValue(id, out var seen) ? seen : ((string, long)?)null;
                return inboxViews.TryGetValue(id, out var view) && view.Owner == owner ? (view.ImpressionId, view.SeenAt) : ((string, long)?)null;
            }
        }

        /// <summary>Read and closed on this device at once (the badge too), before the server's word.</summary>
        async Task ReadHereAsync(string owner, IReadOnlyCollection<string> ids)
        {
            var count = await EditCopy(owner, copy =>
            {
                var dropped = 0;
                foreach (var raw in (copy.Inbox?.Items ?? new JArray()).OfType<JObject>())
                {
                    if (!ids.Contains(Text(raw["id"]))) continue;
                    if (raw["read"]?.Type != JTokenType.Boolean || !(bool)raw["read"]!) dropped++;
                    raw["read"] = true;
                    raw["closed"] = true;
                }
                copy.UnreadCount = Math.Max(0, copy.UnreadCount - dropped);
                return dropped > 0 ? copy.UnreadCount : (int?)null;
            });
            if (!count.HasValue) return;
            int current;
            lock (gate) current = unread.TryGetValue(owner, out var n) ? n : count.Value;
            SetUnread(owner, Math.Min(count.Value, current));
        }

        async Task<List<Queued>> EntriesAsync(string owner)
        {
            var output = new List<Queued>();
            foreach (var key in await store.KeysAsync(QueuePrefix(owner)))
            {
                var entry = await Json.Get<Queued>(store, key);
                if (entry != null) output.Add(entry);
            }
            return output.OrderBy(e => e.MadeMs).ThenBy(e => e.EntryId, StringComparer.Ordinal).ToList();
        }

        /// <summary>How many events wait on this device for the signed-in player.</summary>
        public async Task<int> WaitingAsync()
        {
            var owner = subject();
            return owner == null ? 0 : (await EntriesAsync(owner)).Count;
        }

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

        async Task QueueAsync(string owner, string id, string type, string surface, string impressionId, long at, long? seenAt)
        {
            var ticket = await TicketOf(owner, id);
            if (ticket == null)
            {
                log($"announcements: {type} of {id} not kept: the SDK has no ticket for it");
                return;
            }
            var (statsAllowed, consentVersion) = consent();
            var made = new Queued
            {
                Owner = owner, Id = id, Ticket = ticket, Type = type, Surface = surface, ImpressionId = impressionId, At = at, SeenAt = seenAt,
                StatsAllowed = statsAllowed, ConsentVersion = consentVersion, Platform = opts.Platform, Build = opts.Build,
            };
            using (await Locks.Take($"{QueuePrefix(owner)}lock"))
            {
                var entries = await EntriesAsync(owner);
                var same = entries.FirstOrDefault(e => e.SameKind(made));
                if (same != null)
                {
                    if (type == "seen" && at < same.At)
                    {
                        same.At = at;
                        await Json.Put(store, QueuePrefix(owner) + same.EntryId, same);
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
                    await store.DeleteAsync(QueuePrefix(owner) + lose.EntryId);
                }
                lock (gate)
                {
                    // Strictly growing on this device: two events of one millisecond keep the order they were made in.
                    lastMade = Math.Max(Wall, lastMade + 1);
                    made.MadeMs = lastMade;
                }
                made.EntryId = Ids.UuidV7();
                await Json.Put(store, QueuePrefix(owner) + made.EntryId, made);
            }
            sendSoon();
        }

        /// <summary>
        /// Sends the signed-in player's events in pieces of `eventsMax`, one request at a time, each piece of one platform and
        /// build. Final answers leave the queue; `deferred` stays and is not chosen for 10 minutes, so it never holds the
        /// entries behind it. Taken while the module is off as well.
        /// </summary>
        public Task<AnnouncementsFlushResult> FlushAsync() => flushing.Run(SendOnce);

        async Task<AnnouncementsFlushResult> SendOnce()
        {
            var owner = subject();
            if (owner == null || stopped) return new AnnouncementsFlushResult();
            await LoadShared();
            AnnouncementsFlushResult result;
            using (await Locks.Take($"{QueuePrefix(owner)}send")) result = await SendFor(owner);
            var next = await NextWakeAsync();
            lock (gate) wakeAt = next;
            return result;
        }

        /// <summary>A deferred event or the rate limit's wait is over: the client's tick sends now (one timer for them all).</summary>
        internal bool Due
        {
            get { lock (gate) return wakeAt.HasValue && Wall >= wakeAt.Value; }
        }

        async Task<AnnouncementsFlushResult> SendFor(string owner)
        {
            var result = new AnnouncementsFlushResult();
            // An entry is sent once per flush: one the server left unanswered waits for the next.
            var answered = new HashSet<string>();
            while (true)
            {
                long now = Wall;
                lock (gate)
                {
                    if (now < backoffUntil)
                    {
                        result.StoppedBy = "events_rate_limited";
                        return result;
                    }
                }
                var ready = (await EntriesAsync(owner)).Where(e => !answered.Contains(e.EntryId) && (!e.DeferredUntil.HasValue || e.DeferredUntil.Value <= now)).ToList();
                if (ready.Count == 0) return result;
                var first = ready[0];
                var piece = ready.Where(e => e.Platform == first.Platform && e.Build == first.Build).Take(shared.EventsMax).ToList();
                var body = new JObject
                {
                    ["platform"] = first.Platform,
                    ["build"] = first.Build,
                    ["events"] = new JArray(piece.Select(e =>
                    {
                        var wire = new JObject
                        {
                            ["entryId"] = e.EntryId, ["id"] = e.Id, ["ticket"] = e.Ticket, ["statsAllowed"] = e.StatsAllowed,
                            ["consentVersion"] = e.ConsentVersion.HasValue ? (JToken)e.ConsentVersion.Value : JValue.CreateNull(),
                            ["type"] = e.Type, ["surface"] = e.Surface, ["impressionId"] = e.ImpressionId, ["at"] = e.At,
                        };
                        if (e.SeenAt.HasValue) wire["seenAt"] = e.SeenAt.Value;
                        return wire;
                    })),
                };
                if (LocaleNow != null) body["locale"] = LocaleNow;
                var ses = session();
                if (ses != null) body["session"] = ses;
                var ticket = TicketNow();
                var seq = await NextSeq(owner);
                JObject json;
                try
                {
                    json = (await api.PlayerAsync("/v1/me/announcements/events", new PlayerCall { Method = "POST", Owner = owner, Json = body })).Json ?? new JObject();
                }
                catch (KrtuworksException err)
                {
                    if (err.Code == "too_many_events" && err.Details["eventsMax"]?.Type == JTokenType.Integer && (int)err.Details["eventsMax"]! >= 1)
                    {
                        var size = (int)err.Details["eventsMax"]!;
                        // Only the piece size moves: the settings' version and values stay what the stored record holds.
                        await SaveShared(stored => stored.EventsMax = size);
                        continue;
                    }
                    if (err.Status == 429)
                    {
                        lock (gate) backoffUntil = Wall + (long)(Math.Max(1, err.RetryAfter ?? 60) * 1000);
                        result.StoppedBy = err.Code;
                        return result;
                    }
                    if (err.KeepsQueued || err.Retryable || err.Status == 401 || err.Code == "account_deleted" || err.Code == "context_changed" || err.Code == "signed_out")
                    {
                        result.StoppedBy = err.Code;
                        return result;
                    }
                    // The piece itself was refused (a malformed body): it would block every send after it.
                    log($"announcements: {piece.Count} events refused ({err.Code}) and dropped");
                    foreach (var e in piece) await store.DeleteAsync(QueuePrefix(owner) + e.EntryId);
                    continue;
                }
                var statusOf = new Dictionary<string, string>();
                foreach (var r in (json["results"] as JArray ?? new JArray()).OfType<JObject>()) statusOf[Text(r["entryId"])] = Text(r["status"]);
                foreach (var e in piece)
                {
                    answered.Add(e.EntryId);
                    if (!statusOf.TryGetValue(e.EntryId, out var status)) continue;
                    if (status == "unknown" && e.MergedFrom != null && !e.UnknownRetried)
                    {
                        // Moved from a merged account: the server may not have followed the merge yet. Tried once more later.
                        e.UnknownRetried = true;
                        e.DeferredUntil = Wall + DeferredWaitMs;
                        await Json.Put(store, QueuePrefix(owner) + e.EntryId, e);
                    }
                    else if (status == "ok" || status == "duplicate" || status == "unknown" || status == "closed")
                    {
                        await store.DeleteAsync(QueuePrefix(owner) + e.EntryId);
                        if (status == "ok") result.Sent++;
                    }
                    else if (status == "deferred")
                    {
                        e.DeferredUntil = Wall + DeferredWaitMs;
                        await Json.Put(store, QueuePrefix(owner) + e.EntryId, e);
                    }
                }
                if (json["unreadCount"]?.Type == JTokenType.Integer && Applies(ticket, true) && !ModuleIsOff)
                {
                    var count = (int)json["unreadCount"]!;
                    var taken = await EditCopy(owner, copy =>
                    {
                        if (seq <= copy.UnreadSeq) return false;
                        copy.UnreadSeq = seq;
                        copy.UnreadCount = count;
                        return true;
                    });
                    if (taken) SetUnread(owner, count);
                }
            }
        }

        // ── Owners ─────────────────────────────────────────────────────────

        /// <summary>
        /// A merged account's queue moves to the player it was merged into (its tickets still hold there). The move can be cut
        /// and run again: an entry the target holds already is not added twice; the source goes last. Closes and clicks are
        /// never dropped by it, so the queue may hold more than 100 until they are sent.
        /// </summary>
        internal async Task MoveAsync(string from, string to)
        {
            if (from == to) return;
            var names = new[] { from, to }.OrderBy(n => n, StringComparer.Ordinal).ToArray();
            using (await Locks.Take($"{QueuePrefix(names[0])}lock"))
            using (await Locks.Take($"{QueuePrefix(names[1])}lock"))
            {
                var source = await EntriesAsync(from);
                if (source.Count > 0)
                {
                    var held = new HashSet<string>((await EntriesAsync(to)).Select(e => e.EntryId));
                    foreach (var e in source.Where(e => !held.Contains(e.EntryId)))
                    {
                        e.Owner = to;
                        e.MergedFrom ??= from;
                        await Json.Put(store, QueuePrefix(to) + e.EntryId, e);
                    }
                    var all = await EntriesAsync(to);
                    while (all.Count > QueueMax)
                    {
                        var lose = Droppable(all);
                        if (lose == null) break;
                        await store.DeleteAsync(QueuePrefix(to) + lose.EntryId);
                        all.Remove(lose);
                    }
                    foreach (var e in source) await store.DeleteAsync(QueuePrefix(from) + e.EntryId);
                }
            }
            // This device's record is the device's: the merged account's entries hold pages back for the player too.
            var old = await Json.Get<Copy>(store, CopyKey(from));
            if (old == null) return;
            await EditCopy(to, copy =>
            {
                foreach (var e in old.Offered) copy.Offered[e.Key] = Math.Max(copy.Offered.TryGetValue(e.Key, out var at) ? at : 0, e.Value);
                return true;
            });
            await store.DeleteAsync(CopyKey(from));
        }

        /// <summary>The account is gone: its queue and copy go too.</summary>
        internal async Task DropAsync(string owner)
        {
            foreach (var key in await store.KeysAsync(QueuePrefix(owner))) await store.DeleteAsync(key);
            await store.DeleteAsync(CopyKey(owner));
            lock (gate) unread.Remove(owner);
        }

        internal void Stop()
        {
            stopped = true;
            foreach (var screen in ScreensNow()) screen.Dispose();
        }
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

        readonly Announcements owner;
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

        internal AnnouncementScreen(Announcements owner, string subject, string surface, IReadOnlyList<AnnouncementItem> items, bool stale, Func<TimeSpan, CancellationToken, Task> delay)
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
            return Announcements.ButtonAt(entry.Item, owner.ServerNowMs);
        }

        /// <summary>True once a check of this screen confirmed the announcement (a press before that waits for it).</summary>
        public bool Confirmed(string id)
        {
            lock (gate) return entries.FirstOrDefault(e => e.Item.Id == id)?.Checked ?? false;
        }

        void Tell()
        {
            WakeWaiters(false);
            try { Changed?.Invoke(); }
            catch (Exception) { /* the app's listener */ }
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
            var timer = Swallow(delay(TimeSpan.FromMilliseconds((60 - owner.RefreshSeconds) * 1000L + Announcements.PressCheckMs), timerStop.Token));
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
            await owner.CheckTicketsAsync(subject, new[] { (id, entry.Item.Ticket, Surface) }, Announcements.PressCheckMs, results =>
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
                button = Announcements.ButtonAt(current.Item, owner.ServerNowMs);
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
