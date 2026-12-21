#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>Why the SDK suggests a guest links a Krtuworks ID now: first_achievement, first_save or play_time.</summary>
    public delegate void LinkReminderHandler(string reason);

    /// <summary>
    /// The Krtuworks SDK's core: one instance per app and environment, the rules of the JS package
    /// (krtuworks-sdk-js/src/client.ts) with the native sign-ins (system browser + loopback, a console's code, Steam).
    /// In Unity, <c>KrtuworksUnity.InitializeAsync</c> builds it with the engine's transport and stores.
    /// </summary>
    public sealed class KrtuworksClient
    {
        /// <summary>The terms a new guest accepts on the age screen (Krtuworks ID Terms + Privacy, the versions this SDK shows).</summary>
        public const string CurrentTerms = Identity.CurrentTerms;

        /// <summary><see cref="State"/> when the SDK is ready.</summary>
        public const string StateReady = ClientConfig.StateReady;

        /// <summary>
        /// <see cref="State"/> when the app asks for the server on the very first launch (`firstLaunch: "online"` in krtuworks-config.json),
        /// there is no player yet, and the server could not be reached: the game shows "connect to play" and tries again with
        /// <see cref="RefreshConfigAsync"/> (or leaves it to the SDK's own refresh).
        /// </summary>
        public const string StateFirstLaunchOffline = ClientConfig.StateFirstLaunchOffline;

        /// <summary>`ready`, or `first_launch_offline` (see <see cref="StateFirstLaunchOffline"/>). Without `firstLaunch: "online"` it is always `ready`: the game starts offline-first.</summary>
        public string State => s.ClientConfig.State;

        const long ConfigMs = 5 * 60_000;

        readonly ClientServices s;
        long lastConfigAt;

        /// <summary>The player changed: signed_in · guest · signed_out · merged · deletion_pending · sanctioned; and while an account is being merged, merging (once) · merging_ended (once).</summary>
        public event Action<IdentityChange>? IdentityChanged;
        /// <summary>A merged account's waiting queues moved to the signed-in player (after the server confirmed the merge).</summary>
        public event Action<MergeSettlement>? MergeSettled;
        /// <summary>
        /// A guest has something to lose (the first achievement, the first save, a while of play) and the app's
        /// `linkReminder` setting says it is time: the game shows its own prompt and, if the player agrees, starts
        /// a sign-in. Remote config `linkReminder`: `{ enabled, afterMinutes, everyDays }` (default on, 30, 3).
        /// </summary>
        public event LinkReminderHandler? LinkReminder;
        /// <summary>
        /// One of the player's bug reports was fixed since the app last looked (at a player's arrival, and on
        /// <see cref="MyBugReportsAsync"/>): the game may tell the player "fixed in <c>FixedIn</c>".
        /// </summary>
        public event Action<BugReportView>? BugFixed;
        /// <summary>
        /// One of the player's crash issues was fixed since the app last looked (at a player's arrival, and on
        /// <see cref="MyCrashesAsync"/>): the game may tell the player "fixed in <c>FixedIn</c>". Told once; with no listener
        /// the fix waits for the next look.
        /// </summary>
        public event Action<CrashIssueView>? CrashFixed;
        /// <summary>
        /// The session proved a Steam account this player does not mirror with, for a reason the player should
        /// hear (told at a player's arrival; <see cref="PlatformLink"/> says the same at any time):
        /// PENDING_CONSENT, a second Steam account: ask whether the progress may also show on it, then
        /// <see cref="AnswerPlatformConsentAsync"/> · LIMIT, a third one: a game mirrors with two at most, one can
        /// be removed at id.krtuworks.com/apps · MISMATCH: this Steam account belongs to another Krtuworks ID.
        /// A refused one is the player's own answer and is not told.
        /// </summary>
        public event Action<PlatformLink>? PlatformLinkNotice;
        /// <summary>
        /// Steam Cloud holds a copy of a mirrored SAVE or PROFILE slot that differs from the server's, and nothing tells
        /// which is newer (the first time this device compares them, or both moved since). The copy waits on the server;
        /// the game asks the player which to keep and calls <see cref="ResolveFileAsync"/> (`keep`: the chosen version's
        /// id, `current`: <c>Server.Id</c>). Told once per waiting copy and launch; nothing in that slot is mirrored
        /// until the player chose.
        /// </summary>
        public event Action<PlatformSaveConflict>? PlatformSaveConflict;

        KrtuworksClient(KrtuworksOptions o)
        {
            s = new ClientServices(o, new ClientHooks
            {
                BugFixed = report => Heard(BugFixed, report),
                CrashFixed = issue => Heard(CrashFixed, issue),
                HasLinkReminderListener = () => LinkReminder != null,
                LinkReminder = reason => Listeners.Each(LinkReminder, one => one(reason)),
                PlatformLinkNotice = link => Listeners.Tell(PlatformLinkNotice, link),
                PlatformSaveConflict = conflict => Listeners.Tell(PlatformSaveConflict, conflict),
                IdentityChanged = change => Listeners.Tell(IdentityChanged, change),
                MergeSettled = settled => Listeners.Tell(MergeSettled, settled),
            });
        }

        /// <summary>Tells the app's listeners; false when nobody listens.</summary>
        static bool Heard<T>(Action<T>? listeners, T value)
        {
            if (listeners == null) return false;
            Listeners.Tell(listeners, value);
            return true;
        }

        /// <summary>
        /// The app's announcements: the window's pages at a cold launch, the "Announcements" section, the unread badge and what
        /// the player did with them (queued on the device, sent with the rest).
        /// </summary>
        public Announcements Announcements => s.Announcements;

        /// <summary>
        /// The player's economy in this app: inventory, catalog, purchases, currency fills and, on Steam, the real-money purchase
        /// with the overlay's approval.
        /// </summary>
        public Economy Economy => s.Economy;

        /// <summary>A phone game's ads: the full-screen right and the rewarded ticket of a match, claimed on the server before the network shows anything.</summary>
        public Ads Ads => s.Ads;

        /// <summary>The player's side of the studio's own server: the narrow token, calls that carry it, the device proof and the licence proof.</summary>
        public StudioServer StudioServer => s.Studio;

        /// <summary>The platform accounts (Steam, Game Center, Play Games) the player mirrors with in this app: list, answer, remove.</summary>
        public PlatformLinks PlatformLinks => s.PlatformLinks;

        /// <summary>Makes the SDK ready: the player and the remote config this device kept, then the server in the background.</summary>
        public static async Task<KrtuworksClient> InitializeAsync(KrtuworksOptions options)
        {
            var krtu = new KrtuworksClient(options);
            var s = krtu.s;
            var owner = (await s.Identity.LoadAsync())?.Subject;
            await s.Config.LoadAsync();
            await s.Presence.LoadAsync(owner);
            await s.Licences.EnsureLoadedAsync();
            s.Lifecycle.StartWith(owner);
            await s.Crashes.StartAsync();
            s.Flusher.Start();
            krtu.lastConfigAt = s.Uptime.ElapsedMilliseconds;
            await krtu.FirstConfigAsync();
            s.Lifecycle.SettleNow();
            _ = krtu.Loop(s.Stopping.Token);
            return krtu;
        }

        /// <summary>The first look at the app's settings: the very first launch of an app that needs the server has to hear from it now, or the game says so.</summary>
        async Task FirstConfigAsync()
        {
            if (s.Options.FirstLaunchOnline && s.Identity.Player == null && s.Config.Value == null)
            {
                try { await s.Config.RefreshAsync(); }
                catch (KrtuworksException err) when (err.Status == 0) { s.ClientConfig.State = ClientConfig.StateFirstLaunchOffline; }
                catch (KrtuworksException) { /* the server answered, just not with a config: the SDK's own refresh asks again */ }
            }
            else _ = Background.Quietly(RefreshConfigAsync());
        }

        /// <summary>The background work: heartbeats, sending every 30 s (2 s after progress), the remote config every 5 min.</summary>
        async Task Loop(CancellationToken stop)
        {
            while (!stop.IsCancellationRequested)
            {
                try { await s.Options.Delay(TimeSpan.FromSeconds(1), stop); }
                catch (OperationCanceledException) { return; }
                var now = s.Uptime.ElapsedMilliseconds;
                await Background.Quietly(s.Sessions.DueAsync());
                await Background.Quietly(s.Crashes.TickAsync());
                if (s.Flusher.Due(now)) await Background.Quietly(FlushAsync());
                if (s.StatMirror != null) await Background.Quietly(s.StatMirror.StoreAsync(false));
                if (now - lastConfigAt >= ConfigMs)
                {
                    lastConfigAt = now;
                    await Background.Quietly(RefreshConfigAsync());
                    await Background.Quietly(s.Presence.RefreshAsync());
                }
            }
        }

        // ── Who plays ─────────────────────────────────────────────────────────

        public Player? Player => s.Identity.Player;

        /// <summary>The SDK's own store, for the small values the ready-made screens keep between launches.</summary>
        internal IKrtuStore Store => s.Store;

        /// <summary>The SDK's wait: the ready-made screens wait through it too (no <c>Task.Delay</c> in WebGL).</summary>
        internal Func<TimeSpan, CancellationToken, Task> Delay => s.Options.Delay;

        internal string IdOrigin => s.Options.IdOrigin;

        /// <summary>The server's time now (the device clock moved by the offset the SDK learned from the server).</summary>
        internal DateTimeOffset ServerNow => DateTimeOffset.FromUnixTimeMilliseconds(s.Clock.ServerNowMs);

        public string Environment => s.Options.Environment;

        /// <summary>The platform's name the client runs as (one of <see cref="Platforms.Names"/>).</summary>
        public string Platform => s.Options.Platform;

        /// <summary>GAME, MOBILE_APP, WEB_APP or DESKTOP_APP, from krtuworks-config.json.</summary>
        public string AppType => s.Options.Type;

        /// <summary>Plays as a guest on this device; a new guest needs the age screen's answers (birth date `yyyy-MM-dd`, <see cref="CurrentTerms"/>). On a platform that gives a ticket, the platform account's player.</summary>
        public Task<Player> SignInAsGuestAsync(string? birthDate = null, string? acceptedTerms = null) => s.SignIns.AsGuestAsync(birthDate, acceptedTerms);

        /// <summary>
        /// Starts again as a new guest after <see cref="SignInAsGuestAsync"/> was refused with `device_key_refused` (the server would not open this device's guest and the player
        /// chose to leave it): the device's key is dropped, the next sign-in as a guest is a new guest and needs the age screen. The old guest account stays on the server
        /// (a Krtuworks ID linked to it still opens it), and what the device kept for it stays on the device. Pass `Details["keyThumbprint"]` of that
        /// error as `refusedKey` and `Details["keyAttempt"]` as `refusedAttempt` when the choice was made on a screen that may have stood open while another client moved on: the key is dropped only
        /// while the device still holds that key and nothing tried it after that refusal (a guest opened with it, a newer refusal), otherwise nothing changes and the next sign-in as a guest takes up the guest the device has now.
        /// Without them the last refusal this client threw is used.
        /// </summary>
        public Task StartNewGuestAsync(string? refusedKey = null, long? refusedAttempt = null) => s.Identity.StartNewGuestAsync(refusedKey, refusedAttempt);

        /// <summary>
        /// Signs in as the Krtuworks ID the platform's game identity is linked to, with the proof
        /// the identity bridge of the options makes. Throws `platform_identity_unavailable` (no bridge, or the player is not signed in to
        /// the game service), `invalid_grant` with `platform_identity_not_linked` (no Krtuworks ID is linked: sign in with the Krtuworks ID
        /// page instead) or `platform_identity_not_configured` (the studio did not set this provider up); the player stays as they were.
        /// </summary>
        public Task<Player> SignInWithPlatformAsync() => s.SignIns.WithPlatformAsync();

        /// <summary>
        /// Desktop sign-in with Krtuworks ID (RFC 8252): opens the system browser on the sign-in page and waits
        /// for it to come back to this app. A guest playing here is carried along unless `carryGuest` is false;
        /// if the guest cannot be carried (offline, refused) nothing starts and it throws `guest_carry_failed`.
        /// </summary>
        public Task<Player> SignInWithBrowserAsync(Action<string> openBrowser, CancellationToken cancel = default, bool carryGuest = true) => s.SignIns.WithBrowserAsync(openBrowser, cancel, carryGuest);

        /// <summary>The scheme a phone app registers so the sign-in page can come back to it (`com.krtuworks.<slug>`).</summary>
        public string AppScheme => s.Identity.AppScheme;

        /// <summary>
        /// Phone sign-in with Krtuworks ID: `authenticate(url, scheme, cancel)` is the platform's
        /// authentication session; it opens `url` and completes with the address the browser came back to on
        /// `scheme`. The Unity layer supplies it for iOS and Android.
        /// </summary>
        public Task<Player> SignInWithAppAsync(Func<string, string, CancellationToken, Task<string>> authenticate, CancellationToken cancel = default, bool carryGuest = true) => s.SignIns.WithAppAsync(authenticate, cancel, carryGuest);

        /// <summary>Finishes a sign-in from the address the browser came back to (a phone app the system closed while the browser was open, started again by that address).</summary>
        public Task<Player> CompleteSignInAsync(string callbackUrl) => s.Identity.CompleteSignInAsync(callbackUrl);

        /// <summary>A console's or TV's sign-in: show <see cref="DeviceLink.UserCode"/> and the address, then <see cref="FinishDeviceLinkAsync"/>.</summary>
        public Task<DeviceLink> StartDeviceLinkAsync(string? deviceName = null) => s.Identity.StartDeviceLinkAsync(deviceName);

        /// <summary>Waits until the player approved the code on another device.</summary>
        public Task<Player> FinishDeviceLinkAsync(DeviceLink link, CancellationToken cancel = default) => s.Identity.FinishDeviceLinkAsync(link, cancel);

        /// <summary>Sends what is queued, ends the session and forgets the player. Whom it signs out is fixed when it starts: a player who signs in while the queue is being sent stays signed in, with their session.</summary>
        public Task SignOutAsync() => s.Lifecycle.SignOutAsync();

        /// <summary>
        /// Lines the platform's cloud (Steam Cloud) up with the mirrored slots now. It runs on its own when a mirrored
        /// session starts, after each save of a mirrored slot and after the player's choice; a copy that waits for the
        /// player is told through <see cref="PlatformSaveConflict"/>. Never throws: a platform failure leaves the slot alone.
        /// </summary>
        public Task SyncPlatformFilesAsync() => s.Mirror.MirrorFilesAsync(null);

        /// <summary>Waits for the work that follows a player's arrival (tests, or a game that wants to know it is done).</summary>
        public Task ReadyAsync() => s.Lifecycle.ReadyAsync();

        // ── Telemetry ─────────────────────────────────────────────────────────

        /// <summary>
        /// Records an event (a ready-made family like `screen_view` or `economy`, or the app's own type).
        /// Nothing is made when its module is off, the owner switched this build's telemetry off, or the
        /// player turned statistics off. Returns whether the event was kept.
        /// </summary>
        public bool Track(string type, object? data = null, EventPosition? position = null, int? schemaVersion = null) => s.Telemetry.Track(type, data, position, schemaVersion);

        /// <summary>A level starts: the SDK counts the attempt and its times and deaths. Levels and deaths are for games only (nothing happens in an app).</summary>
        public Task LevelStartAsync(LevelRef level) => s.Telemetry.LevelStartAsync(level);

        public void LevelComplete(double? score = null) => s.Telemetry.LevelFinish("complete", score);

        public void LevelFail(double? score = null) => s.Telemetry.LevelFinish("fail", score);

        public void LevelQuit() => s.Telemetry.LevelFinish("quit", null);

        public void LevelCheckpoint(string name) => s.Telemetry.LevelCheckpoint(name);

        public Task LevelRestartAsync() => s.Telemetry.LevelRestartAsync();

        /// <summary>A death, counted toward the level in play and told with its place. Games only: false in an app.</summary>
        public bool Death(string cause, string? enemy = null, EventPosition? position = null) => s.Telemetry.Death(cause, enemy, position);

        /// <summary>
        /// Where the player is now; call it as often as you like (every frame is fine). At most one `position_sample`
        /// goes out per <see cref="KrtuworksOptions.PositionSampleSeconds"/> of active play, carrying the seconds since
        /// the one before, with the level in play. Games only, with the positions module on; returns whether a sample was kept.
        /// </summary>
        public bool SamplePosition(EventPosition position) => s.Telemetry.SamplePosition(position);

        /// <summary>An error the game caught, as the errors family tells it (kind: exception, crash, assert, other).</summary>
        public bool Error(Exception err, string kind = "exception", string? fingerprint = null, bool handled = true) =>
            Error($"{err.GetType().Name}: {err.Message}", kind, fingerprint, handled);

        public bool Error(string message, string kind = "exception", string? fingerprint = null, bool handled = true) => s.Telemetry.Error(message, kind, fingerprint, handled);

        // ── Bug reports ───────────────────────────────────────────────────────

        /// <summary>The categories of a bug report, the same menu in every app.</summary>
        public static IReadOnlyList<string> BugCategories => BugReports.Categories;

        /// <summary>
        /// A bug report from the player. The SDK adds the platform, build, device, language, level in play,
        /// frame rate, the last 50 events and the log lines. The report is kept on this device first and sent
        /// when it can be, its screenshot right after it; a player sends at most 5 an hour and 20 a day in an
        /// app. Refused at once when the owner turned bug reports off (`module_disabled`) or the input can never
        /// be taken (`invalid_request`). Returns the report's id on this device.
        /// </summary>
        public Task<string> ReportBugAsync(BugReportInput input) => s.BugApi.ReportAsync(input);

        /// <summary>A line for the log of the next bug or crash report (kept in memory, the last 32 KB; sent only inside a report, a crash's only with statistics on).</summary>
        public void Log(string message) => s.Telemetry.Log(message);

        /// <summary>The player's bug reports in this app, newest first, with their status and the build a fix shipped in.</summary>
        public Task<List<BugReportView>> MyBugReportsAsync() => s.Bugs.MineAsync();

        // ── Crash reports ─────────────────────────────────────────────────────

        /// <summary>
        /// An exception the game caught but wants seen as a crash (<see cref="CrashReportInput.Handled"/> is true by default).
        /// Exceptions the game does not catch are reported by the Unity layer itself (<see cref="KrtuworksOptions.CaptureCrashes"/>).
        /// The crash (its type, message, stack, device, memory, build) always goes; the level, place, last events and log
        /// lines, the picture and the frames only while the player's statistics are on. Kept on this device first and
        /// sent when it can be; null when the crashReports module is off, the same crash came less than a minute ago,
        /// or 50 wait. Returns the report's id on this device.
        /// </summary>
        public Task<string?> ReportCrashAsync(Exception error, CrashReportInput? input = null) => s.CrashApi.ReportAsync(error, input ?? new CrashReportInput());

        /// <summary>The crash issues the player ran into in this app, newest first, with the build a fix shipped in.</summary>
        public Task<List<CrashIssueView>> MyCrashesAsync() => s.Crashes.MineAsync();

        /// <summary>
        /// How the last launch ended when it ended without closing in front of the player (a crash, a kill, a native
        /// crash with a dump): the game may ask "what happened?" or, on a crash loop, start in a safe mode. Null after a clean end.
        /// It is a fact for the game; reports are made only where there is evidence (a dump, a low-memory warning).
        /// </summary>
        public CrashedLastTime? CrashedLastTime => s.Crashes.CrashedLastTime;

        /// <summary>
        /// A crash found some seconds into the run: the launch that crashed was still seen alive when this one started (a relaunch within
        /// 30 seconds), so it was judged once its time was up. Its report and count are made; `Late` is true, the moment to ask the player
        /// or to start in a safe mode has passed. A crash <see cref="CrashedLastTime"/> already knew from the start is not told again.
        /// </summary>
        public event Action<CrashedLastTime> CrashedLate
        {
            add => s.Crashes.Late += value;
            remove => s.Crashes.Late -= value;
        }

        /// <summary>The engine layer reports errors the game did not catch (<see cref="KrtuworksOptions.CaptureCrashes"/>).</summary>
        internal bool CaptureCrashes => s.Options.CaptureCrashes;

        /// <summary>An error nobody caught, from the engine's handlers: one report, handled false. `pictures` is false where the process may be ending.</summary>
        internal Task<string?> CaptureUnhandledAsync(CrashThrown thrown, bool fatal, bool pictures) => s.CrashApi.CaptureUnhandledAsync(thrown, fatal, pictures);

        /// <summary>The main loop is alive (the engine layer calls this every frame; the hang watch reads it from its own thread).</summary>
        internal void StampMainLoop() => s.Crashes.Stamp();

        /// <summary>The app is in front of the player (focused and not paused) or not.</summary>
        internal void SetInFront(bool inFront) => s.Crashes.SetForeground(inFront);

        /// <summary>The system warned that memory is low.</summary>
        internal void NoteLowMemory() => s.Crashes.NoteLowMemory();

        /// <summary>The hang check at a given moment (the watch's own timer calls it with the clock).</summary>
        internal Task CheckHangAsync(long nowMs) => s.Crashes.CheckHangAsync(nowMs);

        /// <summary>
        /// Reports another player's profile picture: <paramref name="subject"/> is the id your app knows them
        /// by (another player of this app, e.g. from your game server), the reason one of
        /// <see cref="AvatarReportReasons"/>, an optional note of at most 300 characters. Krtuworks reviews it;
        /// the reporter is never told an outcome. Once per player and picture (again answers true:
        /// already reported), at most 10 a day (<c>too_many_reports</c>). Needs a connection: nothing waits on
        /// this device.
        /// </summary>
        public Task<bool> ReportAvatarAsync(string subject, string reason, string? note = null) => s.Profile.ReportAvatarAsync(subject, reason, note);

        /// <summary>The player's statistics choice in this app (on by default). Off: no event is made or kept.</summary>
        public Task<bool> GetTelemetryOptOutAsync() => s.Consent.GetAsync();

        public Task SetTelemetryOptOutAsync(bool optOut) => s.Consent.SetAsync(optOut);

        // ── Progress ──────────────────────────────────────────────────────────

        /// <summary>Adds to a SUM stat. Kept on the device until the server has it; never lost, never counted twice.</summary>
        public Task IncrementStatAsync(string key, double by = 1) => s.ProgressApi.IncrementStatAsync(key, by);

        /// <summary>Reports a value to a MAX, MIN or LATEST stat.</summary>
        public Task SetStatAsync(string key, double value) => s.ProgressApi.SetStatAsync(key, value);

        /// <summary>
        /// Reports a score for a leaderboard. Kept on the device until the server has it, like a stat: never lost, never
        /// counted twice. The board decides what it does (KEEP_BEST keeps the better score, FORCE_UPDATE takes it; a
        /// score outside the board's range is refused for good). <paramref name="details"/> are 1 to 64 bytes the game keeps with the score.
        /// </summary>
        public Task SubmitScoreAsync(string key, long value, byte[]? details = null) => s.ProgressApi.SubmitScoreAsync(key, value, details);

        /// <summary>The app's leaderboards with the player's score and rank (names in <paramref name="locale"/>, else the SDK's locale).</summary>
        public Task<List<LeaderboardView>> GetLeaderboardsAsync(string? locale = null) => s.Leaderboards.GetAsync(locale);

        /// <summary>
        /// A page of a leaderboard in its order. <paramref name="scope"/> `global` reads from <paramref name="offset"/>; `around`
        /// centres the page on the player (a player with no score gets the top; the offset stays 0). 1 to 100 rows.
        /// <paramref name="period"/> names a finished period of a board that starts over (from <see cref="GetLeaderboardPeriodsAsync"/>):
        /// its archived top 1000; null reads the current one.
        /// </summary>
        public Task<LeaderboardEntries> GetLeaderboardEntriesAsync(string key, string scope = "global", int limit = 25, int offset = 0, string? period = null) =>
            s.Leaderboards.EntriesAsync(key, scope, limit, offset, period);

        /// <summary>The finished periods of a board that starts over (a board that never does has none), the latest first; 1 to 100 per page.</summary>
        public Task<LeaderboardPeriods> GetLeaderboardPeriodsAsync(string key, int limit = 25, int offset = 0) => s.Leaderboards.PeriodsAsync(key, limit, offset);

        /// <summary>
        /// Unlocks an achievement here (kept until the server has it) and on the platform when its id there is known
        /// and the session's platform account is mirrored for this player (else the next sync does it).
        /// </summary>
        public Task UnlockAchievementAsync(string key) => s.ProgressApi.UnlockAchievementAsync(key);

        /// <summary>The app's stats and achievements with the player's values (names in the SDK's locale where the app has them).</summary>
        public Task<ProgressView> GetProgressAsync() => s.ProgressApi.GetProgressAsync();

        /// <summary>
        /// Lines achievements and stats up with the platform's (Steam): what the platform has is unlocked here, what
        /// this player has here is unlocked there, and what support took back here is cleared there too; the stats
        /// the platform holds are read and sent, the server takes them in by each stat's kind (`StatsImported`) and
        /// names the values the platform should hold (`StatsToPlatform`, set and stored at once). Runs once per
        /// launch on its own when the session's Steam account is mirrored; call it after a platform sign-in. The open
        /// session goes with it: the server mirrors only with the Steam account the session proved
        /// (`409 platform_link_mismatch`, <c>Details["state"]</c>, when that account is not mirrored for this player).
        /// </summary>
        public Task<(List<string> UnlockedHere, List<string> ToPlatform, List<string> ToClear, List<string> StatsImported, List<string> StatsToPlatform)> SyncPlatformAchievementsAsync() =>
            s.Mirror.SyncAchievementsAsync();

        /// <summary>The platform account (Steam) the open session proved and whether this player mirrors with it; null when none was proved.</summary>
        public PlatformLink? PlatformLink => s.Sessions.Session?.PlatformLink;

        /// <summary>
        /// The player's answer, from the game's own dialog, for the Steam account the session proved while it waits
        /// (<see cref="PlatformLinkNotice"/> with PENDING_CONSENT): allowed, the progress mirrors with it in every game (the
        /// achievements line up at once); refused, it is never asked again (the account site at id.krtuworks.com/apps
        /// changes either). Nothing waiting: <c>consent_not_pending</c>, nothing sent.
        /// </summary>
        public Task<PlatformLink> AnswerPlatformConsentAsync(bool allow) => s.Mirror.AnswerConsentAsync(allow);

        /// <summary>Progress the server refused for good (a retired stat, a wrong value): for the game's own diagnostics.</summary>
        public IReadOnlyList<ProgressRefusal> ProgressRefusals => s.Progress.Refusals.ToList();

        // ── What the player owns (the game and its DLCs) ──────────────────────

        /// <summary>
        /// The player's licences as the server last said them (kept on this device, so an earlier launch's answer is here when the server
        /// cannot be reached): the game (`Sku` base) first, then the DLCs. <see cref="Entitlement.Checked"/> marks what the server confirmed
        /// with the platform in this launch. Empty for an app that is not a game.
        /// </summary>
        public IReadOnlyList<Entitlement> Entitlements => s.Options.Game ? s.Licences.List() : new List<Entitlement>();

        /// <summary>Asks the server for the stored licences now (`GET /v1/me/entitlements`) and keeps the answer. Throws when the server cannot be reached.</summary>
        public Task<IReadOnlyList<Entitlement>> RefreshEntitlementsAsync() =>
            s.Options.Game ? s.Licences.RefreshAsync() : Task.FromResult<IReadOnlyList<Entitlement>>(new List<Entitlement>());

        /// <summary>
        /// Whether the player owns the DLC with this product key. The server's answer for this launch first (its check of the session's Steam
        /// ticket); when the server could not check, the platform client's own answer (Steam took the money, so Steam is authoritative);
        /// without that, the last answer the server gave on an earlier launch. False for an unknown key and for an app that is not a game.
        /// </summary>
        public bool OwnsDlc(string key) => s.Options.Game && s.Licences.OwnsDlc(key);

        // ── Rich presence ─────────────────────────────────────────────────────

        /// <summary>
        /// Shows the player's state (`in_level`) on the platform's rich presence (Steam), with the values of the parameters the state
        /// declares. LEVEL (the level in play) and SESSION_MINUTES (minutes of play this session) fill themselves when the game gives
        /// none and follow a level start and each heartbeat; any other parameter without a value is <c>param_missing</c>. A value is
        /// text (numbers in the invariant culture) cut to 256 UTF-8 bytes; a parameter the state does not declare is dropped. Never
        /// throws for the reasons <see cref="PresenceResult"/> names; a player who hides their presence keeps the state waiting for
        /// <see cref="SetPresenceVisibleAsync"/>.
        /// </summary>
        public Task<PresenceResult> SetPresenceAsync(string key, IDictionary<string, object>? parameters = null) => Task.FromResult(s.Presence.Set(key, parameters));

        /// <summary>Clears the platform's presence and forgets the state the game wanted shown.</summary>
        public void ClearPresence() => s.Presence.Clear();

        /// <summary>
        /// The party the player is in, for the platform's "join" and group display (Steam's player group): written with every state and
        /// at once. Null clears it; <paramref name="size"/> is the party's current size.
        /// </summary>
        public void SetPresenceGroup(string? groupId, int? size = null) => s.Presence.SetGroup(groupId, size);

        /// <summary>Whether the player shows their presence, as this device last knew it; null before the first read. The player's own choice, kept on the server.</summary>
        public bool? PresenceVisible => s.Presence.Visible;

        /// <summary>The player's choice to show their presence. Off clears the platform's presence at once and keeps the state the game wanted; on writes it again. <c>module_disabled</c> while presence is off in this app.</summary>
        public Task SetPresenceVisibleAsync(bool visible) => s.Presence.SetVisibleAsync(visible);

        // ── The app's settings, A/B tests, status ─────────────────────────────

        public Task RefreshConfigAsync() => s.ClientConfig.RefreshAsync();

        /// <summary>The owner's gates for this build: maintenance, a newer minimum version, a switch.</summary>
        public Gate GetGate() => s.ClientConfig.GetGate();

        /// <summary>The modules the owner left on (all of them until the config says otherwise).</summary>
        public Dictionary<string, bool> ModuleStates() => s.Config.ModuleStates();

        /// <summary>The player's A/B groups; their values take over the config's (<see cref="Value"/>).</summary>
        public Task<List<Experiment>> RefreshExperimentsAsync() => s.ClientConfig.RefreshExperimentsAsync();

        /// <summary>A remote config value, the player's A/B group's when one varies it (only while the A/B module is on).</summary>
        public JToken? Value(string key) => s.ClientConfig.Value(key);

        /// <summary>A remote config value as `T`, or `fallback` when the owner set none (or it is not a `T`).</summary>
        public T Value<T>(string key, T fallback) => s.ClientConfig.Value(key, fallback);

        public Task<JObject> GetStatusAsync() => s.ClientConfig.GetStatusAsync();

        // ── The player's card ─────────────────────────────────────────────────

        public Task<PlayerProfile> GetProfileAsync() => s.Profile.GetAsync();

        /// <summary>Writes the named fields of the player's card (a null value clears one).</summary>
        public Task<PlayerProfile> UpdateProfileAsync(IDictionary<string, object?> fields) => s.Profile.UpdateAsync(fields);

        // ── Files ─────────────────────────────────────────────────────────────

        public Task<SlotList> ListFilesAsync() => s.Files.ListAsync();

        /// <summary>A slot's current version; null when `ifNoneMatch` (a version id held) is still current.</summary>
        public Task<FileRead?> ReadFileAsync(string slot, SaveDevice? device = null, string? ifNoneMatch = null) => s.Files.ReadAsync(slot, device, ifNoneMatch);

        /// <summary>
        /// Saves a new version of a SAVE or PROFILE slot over `baseVersion` (the version the game read, null for
        /// an empty slot). Throws `file_conflict` (`Details["current"]`) when another device saved first.
        /// </summary>
        public Task<FileVersion> SaveFileAsync(string slot, byte[] data, string? baseVersion) => s.FileSaves.SaveAsync(slot, data, baseVersion);

        /// <summary>Saves a version of a SAVE or PROFILE slot with no check against the slot's current version (the new save wins). To guard against another device's save, name the version read: <see cref="SaveFileAsync(string, byte[], string?)"/>.</summary>
        public Task<FileVersion> SaveFileAsync(string slot, byte[] data) => s.FileSaves.SaveUncheckedAsync(slot, data);

        /// <summary>
        /// Saves a SETTINGS slot (the latest wins), or DEVICE_SETTINGS with this device's id and description. A slot is written at most
        /// once every 30 seconds: a save inside that time waits (the call completes when it was written), and a newer save of the slot
        /// replaces it (<c>save_replaced</c>). What waits is written when the app pauses or ends.
        /// </summary>
        public Task<FileVersion> SaveSettingsAsync(string slot, byte[] data, SaveDevice? device = null) => s.FileSaves.SaveSettingsAsync(slot, data, device);

        public Task<List<WaitingSave>> WaitingSavesAsync(string owner) => s.Files.WaitingForAsync(owner);

        public Task<FileVersion> AdoptWaitingSaveAsync(string uploadId, string? baseVersion) => s.Files.AdoptWaitingAsync(uploadId, baseVersion);

        public Task DiscardWaitingSaveAsync(string uploadId) => s.Files.DiscardWaitingAsync(uploadId);

        /// <summary>
        /// The player's choice between a slot's version and the one waiting (a merged account's, or the platform cloud's copy,
        /// <see cref="PlatformSaveConflict"/>): keep `keep` over `current` (the one the player saw). A mirrored slot's kept
        /// version then goes to the platform's cloud too.
        /// </summary>
        public Task<FileVersion> ResolveFileAsync(string slot, string keep, string current) => s.FileSaves.ResolveAsync(slot, keep, current);

        // ── A guest's own account (no e-mail, no account site: the device key proves it) ──

        /// <summary>Asks to delete this guest account (90 days; signing in as the guest is then only for cancelling or the data copy).</summary>
        public Task<string> RequestGuestDeletionAsync() => s.Guest.RequestDeletionAsync();

        public Task<string> CancelGuestDeletionAsync() => s.Guest.CancelDeletionAsync();

        /// <summary>The guest's data copy: asks for a new one with `request`; a ready copy comes with a 15-minute download address.</summary>
        public Task<JObject> GuestDataExportAsync(bool request = false) => s.Guest.DataExportAsync(request);

        // ── Sending and the app's lifecycle ───────────────────────────────────

        /// <summary>Sends what waits: progress first (it must not wait behind telemetry), then crash and bug reports, then events. One send at a time.</summary>
        public Task<SendResult> FlushAsync() => s.Flusher.FlushAsync();

        /// <summary>The validator's round: a session opened, kept alive once and ended, every step answered.</summary>
        internal Task SessionRoundAsync() => s.Sessions.RoundAsync();

        /// <summary>The platform's services the SDK uses (Steam), null in an app that is not a game.</summary>
        internal IPlatformServices? PlatformServices => s.Platform;

        /// <summary>What waits on this device for the signed-in player (or the anonymous queue).</summary>
        public Task<(int Events, int Progress, int BugReports, int CrashReports)> WaitingAsync() => s.Flusher.WaitingAsync();

        /// <summary>The app went to the background or came back (Unity: OnApplicationPause / OnApplicationFocus).</summary>
        public void SetForeground(bool foreground)
        {
            s.Sessions.SetForeground(foreground);
            if (foreground)
            {
                s.Announcements.Foreground();
                if (s.Announcements.Due) _ = Background.Quietly(FlushAsync());
                return;
            }
            _ = Background.Quietly(s.Events.PersistAsync());
            _ = Background.Quietly(s.Files.FlushSettingsAsync());
            if (s.StatMirror != null) _ = Background.Quietly(s.StatMirror.StoreAsync(true));
        }

        /// <summary>The network came back: the queues try at once.</summary>
        public void Online() => _ = Background.Quietly(OnlineAsync());

        /// <summary>The same, and the send it starts (a caller that wants that send's answer awaits it: a second ask can find the first one done).</summary>
        internal Task<SendResult> OnlineAsync()
        {
            s.Lifecycle.ResetBackoffs();
            s.Sessions.RetryOpenSoon();
            if (s.ClientConfig.State != ClientConfig.StateReady) _ = Background.Quietly(RefreshConfigAsync());
            return FlushAsync();
        }

        /// <summary>Stops the SDK: the level in play ends as a quit, the session ends, what waits is written to the store.</summary>
        public async Task ShutdownAsync()
        {
            s.Stopping.Cancel();
            s.Announcements.Stop();
            s.Levels.Finish("quit", null);
            await Background.Quietly(s.Files.FlushSettingsAsync());
            await s.Events.PersistAsync();
            if (s.StatMirror != null) await Background.Quietly(s.StatMirror.StoreAsync(true));
            await Background.Quietly(s.Crashes.EndAsync());
            await s.Sessions.EndAsync();
        }

    }
}
